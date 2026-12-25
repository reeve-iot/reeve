using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.PluginHost.Tests.NativePlugins;

public sealed class NativePluginHostTests : IAsyncLifetime
{
    private const string Command = "plugin.input.command";

    private static readonly InstanceCapabilities Capabilities = new([InstanceContracts.Input, InstanceContracts.Drain], new InstanceFacts(null, null, null, null));
    private static readonly PluginHealthReport Healthy = new(PluginHealthStatus.Healthy, "fine", DateTimeOffset.UnixEpoch);

    private static readonly (string, string)[] Answers =
    [
        (LifecycleTargets.Create, NativeRig.Json(new CreateInstanceResponse(Capabilities), PoolPluginJson.Default.CreateInstanceResponse)),
        (LifecycleTargets.Start, NativeRig.Json(new StartInstanceResponse(Healthy, new InstanceMenu(null, null, null, [])), PoolPluginJson.Default.StartInstanceResponse)),
        (LifecycleTargets.Health, NativeRig.Json(Healthy, PoolPluginJson.Default.PluginHealthReport)),
        (DrainTargets.Capture, NativeRig.Json(new DrainState([7, 8]), PoolPluginJson.Default.DrainState)),
    ];

    private readonly NativeRig rig = new();
    private readonly PoolSide pool = new();
    private readonly NativeInstanceRuntime instances;
    private readonly NativeScopeHost scopes;

    public NativePluginHostTests()
    {
        instances = new NativeInstanceRuntime(rig.Native, pool);
        scopes = new NativeScopeHost(rig.Native, pool);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => rig.DisposeAsync();

    [Fact]
    public async Task A_type_is_described_from_its_file_once_its_process_is_ready()
    {
        var described = await DescribeAsync(rig.Offer());

        described.Should().BeEquivalentTo(new PluginTypeDescriptor(NativeRig.TypeId, NativeRig.Declared.Factory, NativeRig.Declared.Parts));
        await rig.Logs.WaitForAsync(static entry => entry.Message == "sonoff: ready");
    }

    [Fact]
    public async Task A_build_of_managed_code_stays_with_the_pool()
    {
        var digest = rig.OfferForeign();
        var instanceId = Guid.NewGuid();

        await DescribeAsync(digest);
        await instances.CreateAsync(Creation(instanceId, digest), Token);
        await scopes.OpenAsync(Opening(Guid.NewGuid(), digest), describe: false, Token);
        await instances.StartAsync(instanceId, Token);
        await instances.DisposeAsync(instanceId, Token);

        pool.Calls.Should().Equal("describe", "create", "open", "start", "dispose");
    }

    [Fact]
    public async Task An_instance_lives_in_the_process_of_its_plugin()
    {
        var instanceId = Guid.NewGuid();

        var capabilities = await instances.CreateAsync(Creation(instanceId, rig.Offer(Answers)), Token);
        var started = await instances.StartAsync(instanceId, Token);
        var health = await instances.HealthAsync(instanceId, Token);
        var drained = await instances.CaptureDrainAsync(instanceId, Token);
        await instances.RestoreDrainAsync(instanceId, [7, 8], Token);
        await instances.DisposeAsync(instanceId, Token);

        capabilities.Should().BeEquivalentTo(Capabilities);
        started.Should().Be(Healthy);
        health.Should().Be(Healthy);
        drained.Should().Equal(7, 8);
        pool.Calls.Should().BeEmpty();
        instances.Find(Context(instanceId)).Should().BeNull();
    }

    [Fact]
    public async Task An_instance_without_drain_is_not_asked_for_its_state()
    {
        var instanceId = Guid.NewGuid();
        var plain = NativeRig.Json(new CreateInstanceResponse(Capabilities with { Contracts = [] }), PoolPluginJson.Default.CreateInstanceResponse);
        await instances.CreateAsync(Creation(instanceId, rig.Offer((LifecycleTargets.Create, plain), (DrainTargets.Capture, "exit"))), Token);

        (await instances.CaptureDrainAsync(instanceId, Token)).Should().BeNull();
    }

    [Fact]
    public async Task Only_calls_of_native_instances_leave_the_pool_process()
    {
        var native = Guid.NewGuid();
        await instances.CreateAsync(Creation(native, rig.Offer(Answers)), Token);
        var handlers = Handlers(instances.Find);

        (await CallAsync(handlers, Context(native), """{"n":1.50}""")).Should().Be("""{"n":1.50}""");
        (await CallAsync(handlers, Context(Guid.NewGuid()), """{"n":1.50}""")).Should().Be("""{"by":"the pool"}""");
    }

    [Fact]
    public async Task A_scope_lives_in_the_process_of_its_plugin_until_it_is_closed()
    {
        var binding = Guid.NewGuid();
        var handlers = Handlers(scopes.Find);

        var described = await scopes.OpenAsync(Opening(binding, rig.Offer()), describe: true, Token);
        var open = await CallAsync(handlers, Context(null, binding), """{"n":1}""");
        await scopes.CloseAsync(binding, Token);
        var closed = await CallAsync(handlers, Context(null, binding), """{"n":1}""");

        JsonSerializer.Deserialize(described.Span, PoolPluginJson.Default.PluginTypeDescriptor)!.PluginTypeId.Should().Be(NativeRig.TypeId);
        open.Should().Be("""{"n":1}""");
        closed.Should().Be("""{"by":"the pool"}""");
        pool.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task What_the_plugin_asks_of_the_host_goes_out_through_the_pool()
    {
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, rig.Offer([.. Answers, (Command, "host host.devices.list")])), Token);

        var asking = $$"""{"instanceId":"{{instanceId}}"}""";
        var answer = await CallAsync(Handlers(instances.Find), Context(instanceId), asking);

        var asked = rig.NextHostCall();
        asked.Target.Should().Be("host.devices.list");
        asked.Payload.Should().Be(asking);
        answer.Should().Be("""{"from":"host"}""");
    }

    [Fact]
    public async Task A_plugin_cannot_ask_the_host_in_the_name_of_another_plugin()
    {
        var (own, other) = (Guid.NewGuid(), Guid.NewGuid());
        await instances.CreateAsync(Creation(own, rig.Offer([.. Answers, (Command, "host host.oauth.tokens.get")])), Token);
        await instances.CreateAsync(Creation(other, rig.Offer([.. Answers, ("other", "plugin")])), Token);

        var asking = () => CallAsync(Handlers(instances.Find), Context(own), $$"""{"instanceId":"{{other}}"}""");

        await asking.Should().ThrowAsync<PoolCallException>();
        rig.HostCalls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(FlowTargets.InstanceActionSubmit)]
    [InlineData(FlowTargets.InstanceRepairSubmit)]
    public async Task A_step_acts_for_its_binding_as_long_as_it_runs(string target)
    {
        var (instanceId, binding) = (Guid.NewGuid(), Guid.NewGuid());
        await instances.CreateAsync(Creation(instanceId, rig.Offer([.. Answers, .. HomeOf(binding), (target, AskHome), (Command, AskHome)])), Token);

        (await CallAsync(Handlers(instances.Find, target), Context(instanceId, target: target), NativeSteps.Submit(target, instanceId, binding).GetRawText())).Should().Be("""{"home":null}""");

        await RefusedAsync(CallAsync(Handlers(instances.Find), Context(instanceId), "{}"));
    }

    [Fact]
    public async Task A_camera_session_acts_for_its_viewer_until_it_is_closed()
    {
        var (instanceId, binding, session) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await instances.CreateAsync(Creation(instanceId, rig.Offer([.. Answers, .. HomeOf(binding), (CameraTargets.Open, NativeRig.Json(new WebRtcOpenAnswer(true, CameraEndReasonWire.Unknown, null), PoolPluginJson.Default.WebRtcOpenAnswer)), (Command, AskHome)])), Token);

        await CallAsync(Handlers(instances.Find, CameraTargets.Open), Context(instanceId, target: CameraTargets.Open), NativeRig.Json(new WebRtcOpenRequest(instanceId, "door", session, binding, null), PoolPluginJson.Default.WebRtcOpenRequest));
        (await CallAsync(Handlers(instances.Find), Context(instanceId), "{}")).Should().Be("""{"home":null}""");

        await CallAsync(Handlers(instances.Find, CameraTargets.Close), Context(instanceId, target: CameraTargets.Close), NativeRig.Json(new WebRtcSessionRef(instanceId, session), PoolPluginJson.Default.WebRtcSessionRef));
        await RefusedAsync(CallAsync(Handlers(instances.Find), Context(instanceId), "{}"));
    }

    [Fact]
    public async Task A_scope_acts_for_its_binding()
    {
        var binding = Guid.NewGuid();
        await scopes.OpenAsync(Opening(binding, rig.Offer([.. HomeOf(binding), (Command, AskHome)])), describe: false, Token);

        (await CallAsync(Handlers(scopes.Find), Context(null, binding), "{}")).Should().Be("""{"home":null}""");
    }

    [Fact]
    public async Task Only_the_process_the_pool_started_gets_the_connection()
    {
        await DescribeAsync(rig.Offer(("start", "stranger")));

        rig.Logs.Entries.Should().ContainSingle(static entry => entry.Message.Contains("another process"));
    }

    [Fact]
    public async Task What_a_plugin_left_behind_is_gone_when_the_pool_starts_again()
    {
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, rig.Offer([.. Answers, (Command, "home")])), Token);
        var home = JsonSerializer.Deserialize<string>(await CallAsync(Handlers(instances.Find), Context(instanceId), "{}"))!;
        Directory.Exists(home).Should().BeTrue();

        rig.StartPoolAgain();

        Directory.Exists(home).Should().BeFalse();
    }

    [Fact]
    public async Task The_directory_of_a_plugin_is_deleted_at_its_end_even_when_the_plugin_has_locked_it()
    {
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, rig.Offer([.. Answers, (Command, "home"), ("start", "lock")])), Token);
        var home = JsonSerializer.Deserialize<string>(await CallAsync(Handlers(instances.Find), Context(instanceId), "{}"))!;
        var plugin = PluginOf(instanceId);
        Directory.Exists(Path.Combine(home, "locked")).Should().BeTrue();

        await instances.DisposeAsync(instanceId, Token);
        await rig.PassTimeUntilAsync(plugin.Ended);

        Directory.Exists(home).Should().BeFalse();
    }

    [Fact]
    public async Task A_state_from_the_feed_is_passed_on()
    {
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, rig.Offer(Answers)), Token);

        var state = $$"""{"instanceId":"{{instanceId}}","on":true}""";
        instances.Feed(instanceId, new FeedDelivery(FeedChannel.Typed, System.Text.Encoding.UTF8.GetBytes(state), Guid.NewGuid(), 3));

        rig.NextHostCall().Payload.Should().Be(state);
    }

    [Fact]
    public async Task A_caller_that_gives_up_is_told_to_the_plugin()
    {
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, rig.Offer([.. Answers, (Command, "wait")])), Token);
        using var caller = new CancellationTokenSource();
        var call = CallAsync(Handlers(instances.Find), Context(instanceId), "{}", caller.Token);
        await CallAsync(Handlers(instances.Find, "plugin.other"), Context(instanceId, null, "plugin.other"), "{}");

        await caller.CancelAsync();

        await call.Awaiting(static call => call).Should().ThrowAsync<OperationCanceledException>();
        rig.NextHostCall().Target.Should().Be("host.cancelled");
    }

    [Fact]
    public async Task Instances_and_scopes_of_one_build_share_a_process()
    {
        var (first, second, binding) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var digest = rig.Offer(Answers);

        await instances.CreateAsync(Creation(first, digest), Token);
        await instances.CreateAsync(Creation(second, digest), Token);
        await scopes.OpenAsync(Opening(binding, digest), describe: false, Token);

        var plugin = PluginOf(first);
        PluginOf(second).Should().BeSameAs(plugin);
        scopes.Find(Context(null, binding))!.Plugin.Should().BeSameAs(plugin);
    }

    [Fact]
    public async Task An_update_starts_beside_the_old_build_which_ends_with_its_last_instance()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var (old, next) = (rig.Offer(Answers), rig.Offer([.. Answers, ("library.stop", "exit")]));
        await instances.CreateAsync(Creation(first, old), Token);
        await instances.CreateAsync(Creation(second, next), Token);
        var ofOld = PluginOf(first);

        await instances.DisposeAsync(first, Token);
        rig.Time.Advance(NativePluginHost.IdleTime);

        (await ofOld.Ended.WaitAsync(NativeRig.HangGuard)).Text.Should().Be("The plugin's process ended with exit code 0.");
        (await CallAsync(Handlers(instances.Find), Context(second), "{}")).Should().Be("{}");
    }

    [Fact]
    public async Task A_process_that_is_needed_again_in_time_goes_on()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var digest = rig.Offer(Answers);
        await instances.CreateAsync(Creation(first, digest), Token);
        var plugin = PluginOf(first);
        await instances.DisposeAsync(first, Token);
        rig.Time.Advance(NativePluginHost.IdleTime - TimeSpan.FromSeconds(1));

        await instances.CreateAsync(Creation(second, digest), Token);
        rig.Time.Advance(NativePluginHost.IdleTime);

        PluginOf(second).Should().BeSameAs(plugin);
        (await instances.HealthAsync(second, Token)).Should().Be(Healthy);
    }

    [Theory]
    [InlineData(FlowTargets.ConfigStart)]
    [InlineData(FlowTargets.ConfigSubmit)]
    [InlineData(FlowTargets.RepairStart)]
    [InlineData(FlowTargets.RepairSubmit)]
    public async Task The_next_step_of_a_flow_finds_the_process_of_the_step_before(string step)
    {
        var digest = rig.Offer();
        var first = await StepAsync(step, digest);
        rig.Time.Advance(NativePluginHost.FlowTime - TimeSpan.FromSeconds(1));

        var second = await StepAsync(step, digest);

        second.Should().BeSameAs(first);
    }

    [Fact]
    public async Task A_process_ends_once_no_flow_can_need_it()
    {
        var digest = rig.Offer();
        var plugin = await StepAsync(FlowTargets.ConfigSubmit, digest);
        rig.Time.Advance(NativePluginHost.FlowTime - TimeSpan.FromSeconds(10));
        await DescribeAsync(digest);

        rig.Time.Advance(NativePluginHost.IdleTime);

        (await plugin.Ended.WaitAsync(NativeRig.HangGuard)).Text.Should().Be("The plugin's process ended with exit code 0.");
    }

    [Fact]
    public async Task A_released_type_ends_its_idle_process_at_once()
    {
        var binding = Guid.NewGuid();
        await scopes.OpenAsync(Opening(binding, rig.Offer(("library.stop", "exit"))), describe: false, Token);
        var plugin = scopes.Find(Context(null, binding))!.Plugin;
        await scopes.CloseAsync(binding, Token);

        await scopes.ReleaseAsync(NativeRig.TypeId, Token);

        await plugin.Ended.WaitAsync(NativeRig.HangGuard);
        pool.Calls.Should().Equal("release");
    }

    [Fact]
    public async Task A_released_type_keeps_the_process_that_still_has_an_instance()
    {
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, rig.Offer(Answers)), Token);

        await scopes.ReleaseAsync(NativeRig.TypeId, Token);

        (await instances.HealthAsync(instanceId, Token)).Should().Be(Healthy);
    }

    [Theory]
    [InlineData("hang")]
    [InlineData("silent")]
    public async Task A_program_that_does_not_get_ready_is_given_up_after_the_patience(string start)
    {
        var describing = DescribeAsync(rig.Offer(("start", start)));
        await rig.Logs.WaitForAsync(static entry => entry.Message == "sonoff: hanging");

        rig.Time.Advance(NativePlugin.StartPatience);

        (await RefusedAsync(describing)).Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_program_that_ends_at_its_start_is_refused_with_its_last_words()
    {
        var refused = await RefusedAsync(DescribeAsync(rig.Offer(("start", "exit"))));

        refused.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        refused.Message.Should().Be("The plugin's process ended with exit code 3. Its last errors:\nthis is no start");
    }

    [Fact]
    public async Task A_program_with_a_library_of_another_build_is_refused()
    {
        var refused = await RefusedAsync(DescribeAsync(rig.Offer("other-build")));

        refused.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        refused.Message.Should().Contain("other-build");
    }

    [Fact]
    public async Task A_program_that_refuses_its_declaration_says_why()
    {
        var hello = NativeRig.Json(new LinkHello(PoolBuild.Current, NativeRig.TypeId, "The block x needs block.execute."), LinkJson.Default.LinkHello);

        var refused = await RefusedAsync(DescribeAsync(rig.Offer(("hello", hello))));

        refused.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        refused.Message.Should().Be("The block x needs block.execute.");
    }

    [Fact]
    public async Task A_start_that_failed_is_tried_again_by_the_next_one()
    {
        var digest = rig.Offer(("start", "exit"));

        await RefusedAsync(DescribeAsync(digest));
        await RefusedAsync(DescribeAsync(digest));

        rig.Logs.Entries.Count(static entry => entry.Message == "sonoff: this is no start").Should().Be(2);
    }

    [Fact]
    public async Task A_program_that_ends_while_it_creates_an_instance_fails_the_creation_with_its_last_words()
    {
        var refused = await RefusedAsync(instances.CreateAsync(Creation(Guid.NewGuid(), rig.Offer((LifecycleTargets.Create, "exit"))), Token));

        refused.Code.Should().Be(PluginCallCodes.PluginFailed);
        refused.Message.Should().Be("The plugin's process ended with exit code 3. Its last errors:\nthis is the end");
    }

    [Fact]
    public async Task When_the_process_dies_calls_in_flight_are_lost_and_later_ones_find_no_instance()
    {
        var instanceId = Guid.NewGuid();
        var digest = rig.Offer([.. Answers, (Command, "wait"), ("plugin.other", "exit")]);
        await instances.CreateAsync(Creation(instanceId, digest), Token);
        var first = PluginOf(instanceId);
        var inFlight = CallAsync(Handlers(instances.Find), Context(instanceId), "{}");
        var deadly = CallAsync(Handlers(instances.Find, "plugin.other"), Context(instanceId, null, "plugin.other"), "{}");

        (await RefusedAsync(inFlight)).Code.Should().Be(PoolCallCodes.SessionEnded);
        (await RefusedAsync(deadly)).Code.Should().Be(PoolCallCodes.SessionEnded);
        instances.Find(Context(instanceId)).Should().BeNull();

        await instances.DisposeAsync(instanceId, Token);
        await instances.CreateAsync(Creation(instanceId, digest), Token);
        PluginOf(instanceId).Should().NotBeSameAs(first);
    }

    [Fact]
    public async Task An_instance_that_moves_to_managed_code_leaves_its_ended_process_behind()
    {
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, rig.Offer([.. Answers, (Command, "exit")])), Token);
        var plugin = PluginOf(instanceId);
        await RefusedAsync(CallAsync(Handlers(instances.Find), Context(instanceId), "{}"));
        await plugin.Ended.WaitAsync(NativeRig.HangGuard);

        await instances.CreateAsync(Creation(instanceId, rig.OfferForeign()), Token);

        instances.EndOf(instanceId).Should().BeNull();
        await instances.DisposeAsync(instanceId, Token);
        pool.Calls.Should().Equal("create", "dispose");
    }

    [Fact]
    public async Task A_running_native_instance_is_not_created_again_in_managed_code()
    {
        var instanceId = Guid.NewGuid();
        await instances.CreateAsync(Creation(instanceId, rig.Offer(Answers)), Token);

        var refused = await RefusedAsync(instances.CreateAsync(Creation(instanceId, rig.OfferForeign()), Token));

        refused.Code.Should().Be(PluginCallCodes.InstanceExists);
        pool.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_that_stops_ends_its_plugins_and_starts_no_more()
    {
        var instanceId = Guid.NewGuid();
        var digest = rig.Offer(Answers);
        await instances.CreateAsync(Creation(instanceId, digest), Token);
        var plugin = PluginOf(instanceId);

        await rig.Native.DisposeAsync().AsTask().WaitAsync(NativeRig.HangGuard);

        plugin.Ended.IsCompleted.Should().BeTrue();
        (await RefusedAsync(DescribeAsync(digest))).Message.Should().Contain("shutting down");
    }

    [Fact]
    public async Task A_pool_that_stops_does_not_wait_for_a_program_to_get_ready()
    {
        var describing = DescribeAsync(rig.Offer(("start", "hang")));
        await rig.Logs.WaitForAsync(static entry => entry.Message == "sonoff: hanging");

        await rig.Native.DisposeAsync().AsTask().WaitAsync(NativeRig.HangGuard);

        (await RefusedAsync(describing)).Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_pool_serves_instances_and_scopes_of_a_native_plugin()
    {
        var (instanceId, binding, subject) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var digest = rig.Offer([.. Answers, (InputTargets.Command, "host host.devices.list")]);
        await using var composed = rig.Pool();

        var described = await composed.DescribeTypeAsync(new TypeDescribe(NativeRig.TypeId, "plugin", digest, "replica-1"), Token);
        await composed.Lifecycle.Instances.CreateAsync(Creation(instanceId, digest), Token);
        var commanded = await composed.CallInstanceAsync(instanceId, new PoolCall(InputTargets.Command, "{}"u8.ToArray(), null, TimeSpan.FromSeconds(30)), Token);
        await composed.OpenScopeAsync(Opening(binding, digest, subject), describe: false, Token);
        var stepped = await composed.CallScopeAsync(NativeRig.TypeId, subject, new PoolCall(BlockTargets.Execute, """{"n":1}"""u8.ToArray(), binding, TimeSpan.FromSeconds(30)), Token);

        Text(described).Should().Contain("Sonoff");
        Text(commanded).Should().Be("""{"from":"host"}""");
        rig.NextHostCall().Target.Should().Be("host.devices.list");
        Text(stepped).Should().Be("""{"n":1}""");
    }

    private const string AskHome = "host " + LinkTargets.Home;

    private static (string, string)[] HomeOf(Guid binding) =>
        [("asked", NativeRig.Json(new LinkHomeRequest(binding), LinkJson.Default.LinkHomeRequest))];

    private NativePlugin PluginOf(Guid instanceId) => instances.Find(Context(instanceId))!.Plugin;

    private static string Text(CallResult result) => System.Text.Encoding.UTF8.GetString(result.Should().BeOfType<CallResult.Ok>().Subject.Payload.Span);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<PoolCallException> RefusedAsync(Task call) =>
        (await call.Awaiting(static call => call).Should().ThrowAsync<PoolCallException>().WaitAsync(NativeRig.HangGuard)).Which;

    private static PoolRequestContext Context(Guid? instanceId, Guid? binding = null, string target = Command)
    {
        var meta = new Dictionary<string, string> { [PoolRequestMeta.Subject] = (instanceId ?? Guid.Empty).ToString("N") };
        if (binding is { } id)
        {
            meta[PoolRequestMeta.Binding] = id.ToString("N");
        }

        return new PoolRequestContext(target, meta);
    }

    private static PoolHandlerRegistry Handlers(Func<PoolRequestContext, NativeUse?> find, string target = Command)
    {
        var served = new PoolHandlerRegistry();
        new NativeHandlers(served, find).Handle(target, static (_, _, _) => Task.FromResult(JsonDocument.Parse("""{"by":"the pool"}""").RootElement));
        return served;
    }

    private static async Task<string> CallAsync(PoolHandlerRegistry handlers, PoolRequestContext context, string payload, CancellationToken cancellationToken = default)
    {
        handlers.TryFind(context.Target, out var handler).Should().BeTrue();
        return (await handler!(context, JsonDocument.Parse(payload).RootElement, cancellationToken).WaitAsync(NativeRig.HangGuard, CancellationToken.None)).GetRawText();
    }

    private static ScopeGrant Grant(string digest) => new(NativeRig.TypeId, "plugin", string.Empty, "replica-1", [], true, [], 2, [], null, 100, digest);

    private static CreateInstanceRequest Creation(Guid instanceId, string digest) =>
        new(instanceId, Guid.NewGuid(), new Dictionary<string, string>(), Grant(digest));

    private static ReadOnlyMemory<byte> Opening(Guid binding, string digest, Guid? subject = null) =>
        JsonSerializer.SerializeToUtf8Bytes(new OpenScopeRequest(binding, subject ?? Guid.NewGuid(), Grant(digest)), PoolPluginJson.Default.OpenScopeRequest);

    private async Task<NativePlugin> StepAsync(string step, string digest)
    {
        var binding = Guid.NewGuid();
        await scopes.OpenAsync(Opening(binding, digest), describe: false, Token);
        await CallAsync(Handlers(scopes.Find, step), Context(null, binding, step), "{}");
        var plugin = scopes.Find(Context(null, binding))!.Plugin;
        await scopes.CloseAsync(binding, Token);
        return plugin;
    }

    private Task<PluginTypeDescriptor?> DescribeAsync(string digest) =>
        instances.DescribeAsync(new InstanceBuild(NativeRig.TypeId, string.Empty, digest, 0, "plugin"), null, Token);

    private sealed class PoolSide : IInstanceRuntime, IScopeHost
    {
        public List<string> Calls { get; } = [];

        public Task<InstanceCapabilities> CreateAsync(CreateInstanceRequest spec, CancellationToken cancellationToken) => Record("create", Capabilities);

        public Task<PluginTypeDescriptor?> DescribeAsync(InstanceBuild build, string? home, CancellationToken cancellationToken) => Record<PluginTypeDescriptor?>("describe", null);

        public Task<PluginHealthReport> StartAsync(Guid instanceId, CancellationToken cancellationToken) => Record("start", Healthy);

        public Task<byte[]?> CaptureDrainAsync(Guid instanceId, CancellationToken cancellationToken) => Record<byte[]?>("capture", null);

        public Task RestoreDrainAsync(Guid instanceId, byte[] state, CancellationToken cancellationToken) => Record("restore", 0);

        public Task DisposeAsync(Guid instanceId, CancellationToken cancellationToken) => Record("dispose", 0);

        public Task<PluginHealthReport> HealthAsync(Guid instanceId, CancellationToken cancellationToken) => Record("health", Healthy);

        public void Feed(Guid instanceId, FeedDelivery delivery) => Calls.Add("feed");

        public Task<ReadOnlyMemory<byte>> OpenAsync(ReadOnlyMemory<byte> opening, bool describe, CancellationToken cancellationToken) => Record("open", ReadOnlyMemory<byte>.Empty);

        public Task CloseAsync(Guid bindingId, CancellationToken cancellationToken) => Record("close", 0);

        public Task ReleaseAsync(string pluginTypeId, CancellationToken cancellationToken) => Record("release", 0);

        private Task<T> Record<T>(string call, T answer)
        {
            Calls.Add(call);
            return Task.FromResult(answer);
        }
    }
}
