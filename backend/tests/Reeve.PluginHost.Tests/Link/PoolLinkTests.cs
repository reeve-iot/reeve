using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Link;

public sealed class PoolLinkTests
{
    private static readonly Guid Subject = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private readonly RecordedHost host = new();
    private readonly RecordedInstances instances = new();
    private readonly ScriptedReplicas replicas = new();
    private readonly RecordedHomes homes = new();
    private readonly ScriptedOutputs outputs = new();
    private readonly RecordingLoggerFactory logs = new();

    [Fact]
    public async Task A_host_call_goes_out_through_the_caller_of_the_pool_with_its_options()
    {
        await using var pair = await StartAsync();
        var options = new PoolCallOptions(TimeSpan.FromSeconds(9), "lane", "owner", PoolCallClass.Urgent, new PoolRoute.Binding(Subject, "replica-a"), "work");

        var answer = await pair.Plugin.CallAsync("host.settings.get", JsonDocument.Parse("""{"n":1.50}""").RootElement, LinkJson.Default.JsonElement, LinkJson.Default.JsonElement, options, CancellationToken.None);

        answer.GetRawText().Should().Be("""{"n":1.50}""");
        host.Calls.Should().Equal(("host.settings.get", options));
    }

    [Fact]
    public async Task A_call_of_another_instance_is_made_by_the_pool()
    {
        await using var pair = await StartAsync();
        var calls = new LinkedInstanceCalls(pair.Plugin);

        await calls.CallAsync(Subject, "plugin.flow.submit", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, TimeSpan.FromSeconds(4), CancellationToken.None);

        instances.Calls.Should().Equal((Subject, "plugin.flow.submit", TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task The_outputs_of_the_pool_are_listed_with_their_health()
    {
        var health = new PluginHealthReport(PluginHealthStatus.Degraded, "slow", DateTimeOffset.UnixEpoch);
        outputs.Known["mail"] = [new PoolOutput(Subject, true, health)];
        await using var pair = await StartAsync();

        var listed = await new LinkedOutputs(pair.Plugin).ListAsync("mail", CancellationToken.None);

        listed.Should().BeEquivalentTo([new PoolOutput(Subject, true, health)]);
    }

    [Fact]
    public async Task The_replicas_come_with_the_hello_and_are_read_again_afterwards()
    {
        replicas.List = [new HostReplica("a", "1", "http://proxy")];
        await using var pair = await StartAsync();
        var view = new LinkedReplicas(pair.Plugin, pair.Time);

        view.Take((await HelloAsync(pair, PoolBuild.Current)).Replicas);
        view.Live.Should().Equal(new HostReplica("a", "1", "http://proxy"));
        view.For(Subject).Should().Be(view.Live[0]);

        await replicas.WaitForReadAsync();
        replicas.List = [new HostReplica("b", "2", null)];
        using var stopping = new CancellationTokenSource();
        var refreshing = view.RefreshAsync(stopping.Token);
        for (var read = 0; read < 2; read++)
        {
            pair.Time.Advance(LinkedReplicas.RefreshInterval);
            await replicas.WaitForReadAsync();
        }

        await stopping.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refreshing);

        view.Live.Should().Equal(new HostReplica("b", "2", null));
    }

    [Fact]
    public async Task A_loan_reaches_the_pool_before_the_call_that_needs_it_and_ends_when_it_is_returned()
    {
        await using var pair = await StartAsync();
        var linked = new LinkedBindingHomes(pair.Plugin);

        var loan = linked.Lend(Subject, "replica-a", "7");
        var lent = await linked.HomeAsync(Subject, CancellationToken.None);
        loan.Dispose();
        var returned = await linked.HomeAsync(Subject, CancellationToken.None);

        lent.Should().Be(new BindingHome("replica-a", "7"));
        returned.Should().BeNull();
    }

    [Fact]
    public async Task Loans_that_were_not_returned_end_with_the_process()
    {
        var receiver = Receiver();
        await using var pair = await LinkPair.StartAsync(receiver, new ScriptedReceiver());
        var linked = new LinkedBindingHomes(pair.Plugin);
        linked.Lend(Subject, "replica-a", null);
        await linked.HomeAsync(Subject, CancellationToken.None);

        receiver.Dispose();

        homes.Lent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_log_line_of_the_plugin_is_written_under_its_own_category()
    {
        await using var pair = await StartAsync();
        using var linked = new LinkedLoggerFactory();
        linked.Use(pair.Plugin, LogLevel.Information);
        var category = $"Plugin.sonoff.{Subject:N}";
        var logger = linked.CreateLogger(category);

        logger.LogDebug("not this");
        logger.LogWarning(new InvalidOperationException("broken"), "The device {Name} is {{gone}}", "lamp");
        await HelloAsync(pair, PoolBuild.Current);

        var line = logs.Entries.Should().ContainSingle(entry => entry.Category == category).Subject;
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().StartWith("The device lamp is {gone}").And.Contain("broken");
    }

    [Theory]
    [InlineData("Reeve.Native", true)]
    [InlineData("Reeve.PluginHost.Instances.PoolInstanceHost", true)]
    [InlineData("Plugin.sonoff.33333333333333333333333333333333", true)]
    [InlineData("Plugin.other.33333333333333333333333333333333", false)]
    [InlineData("Plugin.sonoff.made-up", false)]
    [InlineData("Microsoft.Hosting.Lifetime", false)]
    public async Task Only_the_categories_of_the_library_are_taken_from_the_plugin(string category, bool taken)
    {
        await using var pair = await StartAsync();

        Log(pair, category, "hello");
        await HelloAsync(pair, PoolBuild.Current);

        logs.Entries.Should().ContainSingle(entry => entry.Message == "hello").Which.Category.Should().Be(taken ? category : "Plugin.sonoff");
        logs.CreatedCategories.Contains(category).Should().Be(taken);
    }

    [Fact]
    public async Task A_plugin_that_invents_instances_does_not_make_a_category_for_each()
    {
        var clock = new FakeTimeProvider();
        await using var pair = await LinkPair.StartAsync(Receiver(clock), new ScriptedReceiver());

        for (var number = 0; number < 2 * PoolLinkReceiver.MaxCategories; number++)
        {
            Log(pair, $"Plugin.sonoff.{Guid.NewGuid():N}", "hello");
            await HelloAsync(pair, PoolBuild.Current);
            clock.Advance(LogWindow.Length);
        }

        logs.CreatedCategories.Count(category => category.StartsWith("Plugin.sonoff.")).Should().BeLessThanOrEqualTo(PoolLinkReceiver.MaxCategories);
    }

    [Fact]
    public async Task Too_many_log_lines_of_the_plugin_are_left_out_and_counted()
    {
        var clock = new FakeTimeProvider();
        await using var pair = await LinkPair.StartAsync(Receiver(clock), new ScriptedReceiver());

        for (var number = 0; number < PoolLinkReceiver.LogLinesPerWindow + 6; number++)
        {
            Log(pair, "Reeve.Native", $"line {number}");
        }

        await HelloAsync(pair, PoolBuild.Current);
        clock.Advance(LogWindow.Length);
        Log(pair, "Reeve.Native", "later");
        await HelloAsync(pair, PoolBuild.Current);

        logs.Entries.Where(entry => entry.Message.StartsWith("line ")).Should().HaveCount(PoolLinkReceiver.LogLinesPerWindow);
        logs.Entries.Select(entry => entry.Message).TakeLast(2).Should().Equal("sonoff: 6 lines were left out.", "later");
    }

    [Fact]
    public async Task A_long_log_line_of_the_plugin_is_cut()
    {
        await using var pair = await StartAsync();
        var text = new string('x', 100_000);

        pair.Plugin.Post(LinkTargets.Log, JsonSerializer.SerializeToUtf8Bytes(new LinkLogLine("Reeve.Native", LogLevel.Error, text, text), LinkJson.Default.LinkLogLine));
        await HelloAsync(pair, PoolBuild.Current);

        logs.Entries.Should().ContainSingle(entry => entry.Category == "Reeve.Native").Which.Message.Length.Should().BeLessThan(3 * LogWindow.TextLength);
    }

    [Theory]
    [InlineData("pool.unknown", "{}")]
    [InlineData(LinkTargets.Log, "no json")]
    public async Task A_message_the_pool_cannot_read_ends_the_link(string target, string payload)
    {
        await using var pair = await StartAsync();

        pair.Plugin.Post(target, ScriptedReceiver.Json(payload));

        await pair.PoolRun.WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task A_plugin_that_lends_without_end_loses_the_link()
    {
        await using var pair = await StartAsync();
        var linked = new LinkedBindingHomes(pair.Plugin);

        for (var number = 0; number <= PoolLinkReceiver.MaxLoans; number++)
        {
            linked.Lend(Guid.NewGuid(), "replica-a", null);
        }

        await pair.PoolRun.WaitAsync(TimeSpan.FromSeconds(60));
        homes.Lent.Should().HaveCount(PoolLinkReceiver.MaxLoans);
    }

    [Theory]
    [InlineData(PoolLinkReceiver.MaxHomeLength + 1, 1)]
    [InlineData(1, PoolLinkReceiver.MaxHomeLength + 1)]
    public async Task A_plugin_that_lends_an_endless_name_loses_the_link(int replicaLength, int incarnationLength)
    {
        await using var pair = await StartAsync();

        new LinkedBindingHomes(pair.Plugin).Lend(Subject, new string('r', replicaLength), new string('i', incarnationLength));

        await pair.PoolRun.WaitAsync(TimeSpan.FromSeconds(60));
        homes.Lent.Should().BeEmpty();
    }

    [Fact]
    public async Task Measurements_of_the_plugin_are_refused_with_the_reason()
    {
        await using var pair = await StartAsync();
        var report = new MetricsReport([new MetricMeter(0, "Other", null, [])], [], [], [], [], 0, Guid.Empty);

        var refused = await Assert.ThrowsAsync<PoolCallException>(() => pair.Plugin.CallAsync(LinkTargets.Measurements, report, PoolPluginJson.Default.MetricsReport, PoolProtocolJson.Default.PoolEmpty, default, CancellationToken.None));

        refused.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        refused.Message.Should().Contain("Other");
    }

    [Fact]
    public async Task A_library_of_another_build_is_refused_on_both_sides()
    {
        var receiver = Receiver();
        await using var pair = await LinkPair.StartAsync(receiver, new ScriptedReceiver());

        var told = await Assert.ThrowsAsync<PoolCallException>(() => HelloAsync(pair, "other-build"));
        var seen = await Assert.ThrowsAsync<PoolCallException>(() => receiver.Hello);

        told.Message.Should().Contain("other-build");
        seen.Message.Should().Be(told.Message);
    }

    [Fact]
    public async Task A_plugin_that_refuses_to_start_says_why()
    {
        var receiver = Receiver();
        await using var pair = await LinkPair.StartAsync(receiver, new ScriptedReceiver());

        await HelloAsync(pair, PoolBuild.Current, "The block x needs the operation block.execute.");

        var seen = await Assert.ThrowsAsync<PoolCallException>(() => receiver.Hello);
        seen.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        seen.Message.Should().Be("The block x needs the operation block.execute.");
    }

    [Fact]
    public async Task A_process_that_ends_before_its_hello_is_not_waited_for()
    {
        var receiver = Receiver();

        receiver.Dispose();

        (await Assert.ThrowsAsync<PoolCallException>(() => receiver.Hello)).Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public void A_loan_that_arrives_after_the_end_of_the_process_is_returned_at_once()
    {
        var receiver = Receiver();
        receiver.Dispose();

        receiver.Post(
            new PoolRequestContext(LinkTargets.Lend, new Dictionary<string, string>()),
            JsonSerializer.SerializeToUtf8Bytes(new LinkLoan(Guid.NewGuid(), Subject, "replica-a", null), LinkJson.Default.LinkLoan));

        homes.Lent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_feed_frame_arrives_as_it_was_sent()
    {
        (Guid InstanceId, FeedFrame Frame) seen = default;
        var plugin = new ScriptedReceiver { OnPost = (context, payload) => seen = LinkFeeds.Read(context.Meta, payload) };
        await using var pair = await LinkPair.StartAsync(new ScriptedReceiver(), plugin);
        var sender = Guid.NewGuid();

        pair.Pool.PostFeed(Subject, new FeedFrame(PoolFeedChannel.Typed, new byte[] { 1, 2, 3 }, sender, long.MaxValue));
        await pair.Pool.SendAsync("plugin.call", ScriptedReceiver.Json("{}"), default, null, CancellationToken.None);

        seen.InstanceId.Should().Be(Subject);
        seen.Frame!.Channel.Should().Be(PoolFeedChannel.Typed);
        seen.Frame.Payload.ToArray().Should().Equal(1, 2, 3);
        seen.Frame.Sender.Should().Be(sender);
        seen.Frame.Sequence.Should().Be(long.MaxValue);
    }

    private static Task<LinkWelcome> HelloAsync(LinkPair pair, string build, string? refusal = null) =>
        pair.Plugin.CallAsync(LinkTargets.Hello, new LinkHello(build, "sonoff", refusal), LinkJson.Default.LinkHello, LinkJson.Default.LinkWelcome, default, CancellationToken.None);

    private Task<LinkPair> StartAsync() => LinkPair.StartAsync(Receiver(), new ScriptedReceiver());

    private static void Log(LinkPair pair, string category, string text) =>
        pair.Plugin.Post(LinkTargets.Log, JsonSerializer.SerializeToUtf8Bytes(new LinkLogLine(category, LogLevel.Warning, text, null), LinkJson.Default.LinkLogLine));

    private PoolLinkReceiver Receiver(TimeProvider? clock = null) =>
        new(new LinkedServices(host, instances, outputs, replicas, homes, logs), "sonoff", clock ?? TimeProvider.System);

    private sealed class RecordedHost : IPoolCaller
    {
        public List<(string Target, PoolCallOptions Options)> Calls { get; } = [];

        public Task<TResponse> CallAsync<TRequest, TResponse>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, PoolCallOptions options, CancellationToken cancellationToken)
        {
            Calls.Add((target, options));
            return Task.FromResult(JsonSerializer.Deserialize(JsonSerializer.Serialize(request, requestInfo), responseInfo)!);
        }
    }

    private sealed class RecordedInstances : IInstanceCalls
    {
        public List<(Guid InstanceId, string Target, TimeSpan? Deadline)> Calls { get; } = [];

        public Task<TResponse> CallAsync<TRequest, TResponse>(Guid instanceId, string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, TimeSpan? deadline, CancellationToken cancellationToken)
        {
            Calls.Add((instanceId, target, deadline));
            return Task.FromResult(JsonSerializer.Deserialize("{}", responseInfo)!);
        }
    }

    private sealed class ScriptedOutputs : IPoolOutputs
    {
        public Dictionary<string, IReadOnlyList<PoolOutput>> Known { get; } = [];

        public Task<IReadOnlyList<PoolOutput>> ListAsync(string pluginTypeId, CancellationToken cancellationToken) =>
            Task.FromResult(Known.GetValueOrDefault(pluginTypeId, []));
    }

    private sealed class ScriptedReplicas : IReplicaView
    {
        private readonly SemaphoreSlim reads = new(0);

        public IReadOnlyList<HostReplica> List { get; set; } = [];

        public bool Complete => true;

        public IReadOnlyList<HostReplica> Live
        {
            get
            {
                reads.Release();
                return List;
            }
        }

        public async Task WaitForReadAsync() => (await reads.WaitAsync(TimeSpan.FromSeconds(60))).Should().BeTrue();

        public HostReplica? For(Guid instanceId) => null;
    }

    private sealed class RecordedHomes : IBindingHomes
    {
        public Dictionary<Guid, BindingHome> Lent { get; } = [];

        public IDisposable Lend(Guid bindingId, string homeReplicaId, string? incarnation)
        {
            Lent[bindingId] = new BindingHome(homeReplicaId, incarnation);
            return new Returned(() => Lent.Remove(bindingId));
        }

        public Task<BindingHome?> HomeAsync(Guid bindingId, CancellationToken cancellationToken) =>
            Task.FromResult(Lent.GetValueOrDefault(bindingId));

        private sealed class Returned(Action give) : IDisposable
        {
            public void Dispose() => give();
        }
    }
}
