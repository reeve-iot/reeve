using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract partial class PooledBlockEndToEndTests(PoolTransport transport)
{
    private const string FixtureTypeId = PooledBlockEngineRig.FixtureTypeId;
    private const string CachedValue = "cached-value";

    private protected static readonly TimeSpan Guard = PooledBlockEngineRig.Guard;

    private protected static IReadOnlyDictionary<string, object?> Literals(params (string Name, object? Value)[] items) =>
        items.ToDictionary(item => item.Name, item => item.Value);

    private protected static object EchoConfiguration => new { Mode = "Plain" };

    private protected static object EmitError => new { policy = "EmitError" };

    private protected static object NoRetry => new { retryEnabled = false, timeoutSeconds = 300 };

    private protected static object Retrying => new { retryEnabled = true, retryCount = 3, retryBackoffSeconds = 0.05, timeoutSeconds = 300 };

    private static IPluginHostServices HostGranting(IPluginDistributedCache cache)
    {
        var fakes = PoolHostFakes.Create(disposable: true);
        fakes.Host.Has<IPluginDistributedCache>().Returns(true);
        fakes.Host.TryGet<IPluginDistributedCache>().Returns(cache);
        return fakes.Host;
    }

    private static IPluginDistributedCache CacheAnswering()
    {
        var cache = Substitute.For<IPluginDistributedCache>();
        cache.GetAsync("block-key", Arg.Any<CancellationToken>()).Returns(CachedValue);
        return cache;
    }

    [Fact]
    public async Task A_workflow_run_executes_the_fixture_block_in_the_pool()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(transport);
        rig.Registry.Find("pool-fixture.echo").Should().BeOfType<PooledWorkflowBlockFactory>();
        var flow = PooledBlockEngineRig.Flow()
            .Block("echo", "pool-fixture.echo", Literals(("Text", "hello")), EchoConfiguration)
            .Capture("echoed", "echo", new Take("Echoed", "Echoed"), new Take("Length", "Length"))
            .Block("probe", "pool-fixture.probe", Literals(("Text", "t"), ("Number", 1.5), ("Count", 3), ("Flag", true), ("When", "2026-03-05T10:00:00+01:00")))
            .Capture("probed", "probe", new Take("Report", "Report"), new Take("Values", "Values"))
            .Block("outputs", "pool-fixture.outputs")
            .Capture(
                "typed", "outputs",
                new Take("Text", "Text"), new Take("Count", "Count"), new Take("When", "When"), new Take("Items", "Items"),
                new Take("Nothing", "Nothing"), new Take("Projected", "Payload", "$.b[1]"));

        await rig.RunAsync(flow);

        var echoed = rig.Capture.Of("echoed");
        echoed["Echoed"].Should().Be("hello");
        echoed["Length"].Should().Be(5L);
        var report = (IReadOnlyDictionary<string, string>)rig.Capture.Of("probed")["Report"]!;
        report.Should().Contain("Text", typeof(string).ToString()).And.Contain("Number", typeof(double).ToString())
            .And.Contain("Count", typeof(long).ToString()).And.Contain("Flag", typeof(bool).ToString())
            .And.Contain("When", typeof(DateTimeOffset).ToString());
        var values = (IReadOnlyDictionary<string, string>)rig.Capture.Of("probed")["Values"]!;
        values["Number"].Should().Be("1.5");
        values["Count"].Should().Be("3");
        values["Flag"].Should().Be("True");
        values["When"].Should().StartWith("2026-03-05T10:00:00").And.EndWith("+01:00");
        var typed = rig.Capture.Of("typed");
        typed["Text"].Should().Be("typed");
        typed["Count"].Should().Be(5L);
        typed["When"].Should().Be(new DateTimeOffset(2026, 3, 5, 10, 0, 0, TimeSpan.FromHours(1)));
        ((IEnumerable<long>)typed["Items"]!).Should().Equal(1L, 2L);
        typed.GetValueOrDefault("Nothing").Should().BeNull();
        typed["Projected"].Should().Be("y");
    }

    [Fact]
    public async Task A_block_calls_a_granted_facade_and_gets_null_for_an_ungranted_one()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(transport);
        var cache = CacheAnswering();
        rig.Host = () => HostGranting(cache);
        var flow = PooledBlockEngineRig.Flow()
            .Block("facades", "pool-fixture.facades")
            .Capture("seen", "facades", new Take("Cached", "Cached"), new Take("Settings", "Settings"));

        await rig.RunAsync(flow);

        rig.Capture.Of("seen")["Cached"].Should().Be(CachedValue);
        rig.Capture.Of("seen")["Settings"].Should().Be("null");
        await cache.Received(1).GetAsync("block-key", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_facade_a_block_kept_after_its_run_fails_without_touching_a_later_run_s_scope()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(transport);
        var caches = new List<IPluginDistributedCache>();
        rig.Host = () =>
        {
            var disposed = false;
            var cache = Substitute.For<IPluginDistributedCache>();
            cache.GetAsync("block-key", Arg.Any<CancellationToken>())
                .Returns(_ => disposed ? Task.FromException<string?>(new ObjectDisposedException("host")) : Task.FromResult<string?>(CachedValue));
            var host = HostGranting(cache);
            ((IAsyncDisposable)host).DisposeAsync().Returns(_ =>
            {
                disposed = true;
                return ValueTask.CompletedTask;
            });
            lock (caches)
            {
                caches.Add(cache);
            }

            return host;
        };
        await rig.RunAsync(PooledBlockEngineRig.Flow()
            .Block("keep", "pool-fixture.facades", Literals(("Mode", "keep")))
            .Capture("kept", "keep", new Take("Outcome", "Outcome")));

        await rig.RunAsync(PooledBlockEngineRig.Flow()
            .Block("use", "pool-fixture.facades", Literals(("Mode", "use-kept")))
            .Capture("used", "use", new Take("Outcome", "Outcome"), new Take("Cached", "Cached")));

        rig.Capture.Of("kept")["Outcome"].Should().Be("kept");
        ((string)rig.Capture.Of("used")["Outcome"]!).Should().StartWith("failed:");
        rig.Capture.Of("used")["Cached"].Should().Be(CachedValue, "the later run's own scope still answers");
        lock (caches)
        {
            caches.Should().HaveCount(2);
        }
    }

    [Fact]
    public async Task Blocks_of_two_runs_share_a_static_and_an_instance_of_the_same_assembly_does_not()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(transport);
        foreach (var run in new[] { "first", "second" })
        {
            await rig.RunAsync(PooledBlockEngineRig.Flow()
                .Block($"count-{run}", "pool-fixture.counting")
                .Capture(run, $"count-{run}", new Take("Factory", "Factory"), new Take("Block", "Block")));
        }

        var first = rig.Capture.Of("first");
        var second = rig.Capture.Of("second");
        second["Factory"].Should().Be(first["Factory"], "the type context reads its factories once");
        ((long)second["Block"]!).Should().Be((long)first["Block"]! + 1, "the two runs count in one static");
        var instanceSeen = await InstanceStaticsAsync(rig);
        instanceSeen.Should().Be("\"0:0\"", "an instance loads the assembly in a context of its own");
    }

    [Fact]
    public async Task A_block_that_returns_five_megabytes_fails_the_node_and_leaves_the_pool_serving()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(transport);
        var served = await rig.Container.ReplicaAsync();
        await rig.RunAsync(PooledBlockEngineRig.Flow()
            .Block("big", "pool-fixture.outputs", Literals(("Mode", "big")), errorPolicy: EmitError)
            .Capture("refused", "big", new Take("Code", "_error", "$.code"), new Take("Message", "_error", "$.message")));

        await rig.RunAsync(PooledBlockEngineRig.Flow()
            .Block("echo", "pool-fixture.echo", Literals(("Text", "after")), EchoConfiguration)
            .Capture("after", "echo", new Take("Echoed", "Echoed")));

        rig.Capture.Of("refused")["Code"].Should().Be("block-output-too-large");
        ((string)rig.Capture.Of("refused")["Message"]!).Should().Contain(PoolFrameCodec.MaxFrameBytes.ToString());
        rig.Capture.Of("after")["Echoed"].Should().Be("after");
        (await rig.Container.ReplicaAsync()).ReplicaId.Should().Be(served.ReplicaId, "the pool was not replaced");
        served.Lost.IsCancellationRequested.Should().BeFalse("the pool kept its session");
        rig.Container.Logs.Entries.Should().NotContain(entry => entry.Message.Contains("POOL_BIG_OUTPUT_MARKER"), "no log line carries the value");
    }

    [Fact]
    public async Task A_secret_input_is_revealed_only_when_the_block_asks()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(transport);
        var headers = new Dictionary<string, string> { ["Authorization"] = "stored-form" };
        var secrets = new RecordingSecrets();

        var echoed = await ExecuteAsync(rig, "pool-fixture.echo", secrets, ("Text", "quiet"), ("Headers", headers));
        var askedBeforeTheBlockAsked = secrets.Asked.Count;
        var revealed = await ExecuteAsync(rig, "pool-fixture.reveal", secrets, ("Headers", headers));

        askedBeforeTheBlockAsked.Should().Be(0, "a block that never asks never has its secret input revealed");
        ((JsonElement)echoed["Echoed"]!).GetString().Should().Be("quiet");
        secrets.Asked.Should().Equal(("Headers", "stored-form"));
        ((JsonElement)revealed["Revealed"]!).GetProperty("Authorization").GetString().Should().Be("revealed");
    }

    [Fact]
    public async Task An_updated_assembly_serves_new_runs_while_a_running_execution_finishes_on_the_old_code()
    {
        using var builds = new FixtureBuilds();
        await using var rig = await PooledBlockEngineRig.StartAsync(transport, (FixtureTypeId, builds.Copy("PluginForPool", appended: null)));
        var newer = rig.Owner(FixtureTypeId, builds.Copy("PluginForPool", appended: [0]), "2.0.0");
        var probe = rig.NewProbe();
        var gate = rig.NewGate();
        await rig.RunAsync(CountingFlow(rig, "before"));
        await rig.RunAsync(CountingFlow(rig, "earlier"));
        var running = await rig.StartRunAsync(PooledBlockEngineRig.Flow()
            .Block("park", "pool-fixture.parking", Literals(("Probe", probe.Path), ("Gate", gate)))
            .Block("count-running", "pool-fixture.counting", after: "park")
            .Capture("running", "count-running", new Take("Factory", "Factory"), new Take("Block", "Block")));
        await probe.WaitForLineAsync("entered");

        await rig.InstallAsync(newer);
        await rig.RunAsync(CountingFlow(rig, "after"));
        PooledBlockEngineRig.Open(gate);
        await running.WaitAsync(Guard);

        rig.Capture.Of("before")["Block"].Should().Be(1L);
        rig.Capture.Of("after")["Block"].Should().Be(1L, "the new context counts its own blocks");
        rig.Capture.Of("running")["Block"].Should().Be(3L, "the execution that was already in the plugin's code finished on the old context");
        ((PooledWorkflowBlockFactory)rig.Registry.Find("pool-fixture.counting")!).Owner.AssemblyPath.Should().Be(newer.AssemblyPath);
    }

    [Fact]
    public async Task A_run_compiled_before_an_update_that_removes_a_port_still_runs_on_the_code_it_was_compiled_against()
    {
        using var builds = new FixtureBuilds();
        await using var rig = await PooledBlockEngineRig.StartAsync(transport, (FixtureTypeId, builds.Copy("PluginForPool", appended: null)));
        var newer = rig.Owner(FixtureTypeId, builds.Copy("PluginForPool", appended: [0]), "2.0.0", parts => parts with
        {
            Blocks = [.. parts.Blocks.Select(block => block.BlockTypeId == "pool-fixture.echo"
                ? block with { Inputs = [.. block.Inputs.Where(input => input.Name != "Case")] }
                : block)],
        });
        var probe = rig.NewProbe();
        var gate = rig.NewGate();
        var running = await rig.StartRunAsync(PooledBlockEngineRig.Flow()
            .Block("park", "pool-fixture.parking", Literals(("Probe", probe.Path), ("Gate", gate)))
            .Block("echo", "pool-fixture.echo", Literals(("Text", "hello"), ("Case", "Upper")), EchoConfiguration, EmitError, after: "park")
            .Capture("echoed", "echo", new Take("Echoed", "Echoed"), new Take("Code", "_error", "$.code"), new Take("Message", "_error", "$.message")));
        await probe.WaitForLineAsync("entered");

        await rig.InstallAsync(newer);
        PooledBlockEngineRig.Open(gate);
        await running.WaitAsync(Guard);

        rig.Registry.Find("pool-fixture.echo")!.Inputs.Select(input => input.Name).Should().NotContain("Case");
        rig.Capture.Of("echoed")["Echoed"].Should().Be("hello", "the run still ran the block after the update");
        rig.Capture.Of("echoed").GetValueOrDefault("Code").Should().BeNull();
    }

    [Fact]
    public async Task A_run_started_after_an_update_that_removes_a_port_does_not_compile_when_a_node_maps_it()
    {
        using var builds = new FixtureBuilds();
        await using var rig = await PooledBlockEngineRig.StartAsync(transport, (FixtureTypeId, builds.Copy("PluginForPool", appended: null)));
        var newer = rig.Owner(FixtureTypeId, builds.Copy("PluginForPool", appended: [0]), "2.0.0", parts => parts with
        {
            Blocks = [.. parts.Blocks.Select(block => block.BlockTypeId == "pool-fixture.echo"
                ? block with { Inputs = [.. block.Inputs.Where(input => input.Name != "Case")] }
                : block)],
        });
        await rig.InstallAsync(newer);

        var run = () => rig.RunAsync(PooledBlockEngineRig.Flow()
            .Block("echo", "pool-fixture.echo", Literals(("Text", "hello"), ("Case", "Upper")), EchoConfiguration, EmitError)
            .Capture("echoed", "echo", new Take("Echoed", "Echoed")));

        (await run.Should().ThrowAsync<WorkflowDoesNotCompileException>()).Which.Message.Should().Contain("Case");
        rig.Capture.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_block_only_type_runs_its_block()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(transport, (PooledBlockEngineRig.BlocksOnlyTypeId, PooledBlockEngineRig.BlocksOnlyPath));
        var served = await rig.Container.ReplicaAsync();
        rig.Registry.Find("blocks-only.counting").Should().BeOfType<PooledWorkflowBlockFactory>();

        await rig.RunAsync(PooledBlockEngineRig.Flow()
            .Block("count", "blocks-only.counting", Literals(("Count", 21)))
            .Capture("after", "count"));

        rig.Capture.Of("after").Should().BeEmpty("the node after the block ran, so the block's call to the pool answered");
        (await rig.Container.ReplicaAsync()).ReplicaId.Should().Be(served.ReplicaId, "the pool was not replaced");
        served.Lost.IsCancellationRequested.Should().BeFalse("the pool kept its session");
    }

    private static async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        PooledBlockEngineRig rig, string blockTypeId, IWorkflowBlockSecrets secrets, params (string Name, object? Value)[] inputs)
    {
        var factory = (PooledWorkflowBlockFactory)rig.Registry.Find(blockTypeId)!;
        await using var run = rig.NewRun();
        var sandbox = (await PooledBlockEngineRig.SandboxAsync(factory, run))!;
        var context = PooledBlockRig.Context(sandbox, factory, secrets: secrets);
        return await factory.Create().ExecuteAsync(Literals(inputs), context, CancellationToken.None).WaitAsync(Guard);
    }

    private static FlowBuilder CountingFlow(PooledBlockEngineRig rig, string name) =>
        PooledBlockEngineRig.Flow()
            .Block($"count-{name}", "pool-fixture.counting")
            .Capture(name, $"count-{name}", new Take("Factory", "Factory"), new Take("Block", "Block"));

    private static async Task<string> InstanceStaticsAsync(PooledBlockEngineRig rig)
    {
        var factory = rig.FixtureFactory();
        var fakes = PoolHostFakes.Create();
        var plugin = (PooledPlugin)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), fakes.Host);
        await plugin.StartAsync(CancellationToken.None).WaitAsync(Guard);
        try
        {
            await plugin.TryGetCapability<IInputPlugin>()!.SendDeviceCommandAsync("fixture-1", "block-statics", "null", CancellationToken.None).WaitAsync(Guard);
        }
        finally
        {
            await plugin.StopAsync(CancellationToken.None).WaitAsync(Guard);
            await plugin.DisposeAsync().AsTask().WaitAsync(Guard);
        }

        return fakes.Events.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync) && (string?)call.GetArguments()[0] == "fixture-1")
            .Select(call => (string)call.GetArguments()[1]!)
            .Single(payload => QuotedPair().IsMatch(payload));
    }

    private sealed class RecordingSecrets : IWorkflowBlockSecrets
    {
        public List<(string Input, string Value)> Asked { get; } = [];

        public ValueTask<IReadOnlyDictionary<string, string>> RevealAsync(
            string input, IReadOnlyDictionary<string, string> value, CancellationToken cancellationToken)
        {
            Asked.Add((input, value["Authorization"]));
            return ValueTask.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["Authorization"] = "revealed" });
        }
    }

    [Fact]
    public async Task Killing_the_pool_mid_execution_sends_a_node_without_retry_through_its_error_policy()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(transport);
        var probe = rig.NewProbe();
        var first = await rig.Container.ReplicaAsync();
        var run = await rig.StartRunAsync(PooledBlockEngineRig.Flow()
            .Block("park", "pool-fixture.parking", Literals(("Probe", probe.Path)), NoRetry, EmitError)
            .Capture("failed", "park", new Take("Code", "_error", "$.code"), new Take("Type", "_error", "$.exceptionType")));
        await probe.WaitForLineAsync("entered");

        await rig.Container.LosePoolAsync();
        await run.WaitAsync(Guard);

        rig.Capture.Of("failed")["Code"].Should().Be("plugin-pool-lost");
        rig.Capture.Of("failed")["Type"].Should().Be(nameof(PooledBlockPoolLostException));
    }

    [GeneratedRegex("^\"\\d+:\\d+\"$")]
    private static partial Regex QuotedPair();
}

public sealed class PooledBlockEndToEndTestsOverPipes() : PooledBlockEndToEndTests(PoolTransport.Pipes)
{
    [Fact]
    public async Task Killing_the_pool_mid_execution_fails_the_node_at_once_and_a_retrying_node_runs_again_after_the_relaunch()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(PoolTransport.Pipes);
        var probe = rig.NewProbe();
        var gate = rig.NewGate();
        var first = await rig.Container.ReplicaAsync();
        var run = await rig.StartRunAsync(PooledBlockEngineRig.Flow()
            .Block("park", "pool-fixture.parking", Literals(("Probe", probe.Path), ("Gate", gate)), Retrying)
            .Capture("parked", "park", new Take("Done", "Done")));
        await probe.WaitForLineAsync("entered");

        await rig.Container.LosePoolAsync();
        await probe.WaitForLineAsync("entered", 2);
        PooledBlockEngineRig.Open(gate);
        await run.WaitAsync(Guard);

        rig.Capture.Of("parked")["Done"].Should().Be("done");
        (await rig.Container.ReplicaAsync()).ReplicaId.Should().NotBe(first.ReplicaId);
        rig.Container.Launcher.Launched.Should().HaveCount(2);
    }
}

public sealed class PooledBlockEndToEndTestsOverWebSocket() : PooledBlockEndToEndTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task A_block_runs_in_the_connecting_process()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(PoolTransport.WebSocket);

        await rig.RunAsync(PooledBlockEngineRig.Flow()
            .Block("count", "pool-fixture.counting")
            .Capture("counted", "count", new Take("Process", "Process")));

        rig.Capture.Of("counted")["Process"].Should().Be((long)rig.Container.ConnectedProcess!.ProcessId);
    }

    [Fact]
    public async Task A_retrying_node_whose_pool_is_lost_runs_out_of_retries_while_no_pool_is_connected()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(PoolTransport.WebSocket);
        var probe = rig.NewProbe();
        var run = await rig.StartRunAsync(PooledBlockEngineRig.Flow()
            .Block("park", "pool-fixture.parking", Literals(("Probe", probe.Path)), Retrying, EmitError)
            .Capture("failed", "park", new Take("Code", "_error", "$.code"), new Take("Type", "_error", "$.exceptionType")));
        await probe.WaitForLineAsync("entered");

        await rig.Container.LosePoolAsync();
        await run.WaitAsync(Guard);

        rig.Capture.Of("failed")["Code"].Should().Be("plugin-pool-lost");
        rig.Capture.Of("failed")["Type"].Should().Be(nameof(PooledBlockPoolLostException));
        probe.Lines().Count(line => line == "entered").Should().Be(1, "no replica exists until the grace has passed, so no retry reached a pool");
    }
}
