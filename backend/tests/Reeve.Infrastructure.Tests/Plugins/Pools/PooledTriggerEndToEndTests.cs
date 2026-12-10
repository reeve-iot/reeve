using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledTriggerEndToEndTests(PoolTransport transport)
{
    private const string FixtureTypeId = PooledBlockEngineRig.FixtureTypeId;
    private protected const string Firing = PooledLiveParts.FiringTriggerTypeId;
    private const string GatedStart = PooledLiveParts.GatedStartTriggerTypeId;

    [Fact]
    public async Task An_armed_fixture_trigger_fires_a_run()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(transport);
        var live = rig.Live!;
        var probe = rig.NewProbe();
        var trigger = await rig.AddTriggerAsync(
            Firing, ("probe", probe.Path), ("fire", "start"), ("key", "arrival"), ("payload", "plain"));

        live.TriggerRegistry.Find(Firing).Should().BeOfType<PooledTriggerFactory>("the registrar registered it from the pool's description");
        await rig.SyncAsync();
        await live.WaitForRunsAsync(1);

        var run = live.Runs.Should().ContainSingle().Which;
        run.WorkflowId.Should().Be(trigger.WorkflowId);
        run.Fire!.TriggerId.Should().Be(trigger.TriggerId);
        run.Fire.AutomationId.Should().Be(trigger.AutomationId);
        run.Fire.Payload["zone"].Should().Be("driveway");
        run.Fire.Payload["confidence"].Should().Be(0.87);
        run.Fire.Payload["flag"].Should().Be(true);
        probe.Lines().Should().Contain($"owner:{rig.UserId:N}", "the context carries the automation owner").And.Contain("config:__triggerId,fire,key,payload,probe");
        live.Runner.ArmFailures.Should().BeEmpty();
    }

    [Fact]
    public async Task Twenty_fires_start_runs_in_their_order()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(transport);
        var live = rig.Live!;
        var probe = rig.NewProbe();
        await rig.AddTriggerAsync(
            Firing, ("probe", probe.Path), ("fire", "start"), ("count", "20"), ("key", "tick"), ("payload", "indexed"));

        await rig.SyncAsync();
        await live.WaitForRunsAsync(20);

        live.Runs.Select(run => Convert.ToInt64(run.Fire!.Payload["index"])).Should().Equal(Enumerable.Range(0, 20).Select(index => (long)index));
    }

    [Fact]
    public async Task A_fire_made_while_the_arm_is_stopping_starts_no_run()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(transport);
        var live = rig.Live!;
        var probe = rig.NewProbe();
        await rig.AddTriggerAsync(Firing, ("probe", probe.Path), ("fire-stop", "true"));
        await rig.SyncAsync();
        await probe.WaitForLineAsync("start");

        await live.Runner.StopLeaderOwnedTriggersAsync().WaitAsync(PooledBlockEngineRig.Guard);
        await probe.WaitForLineAsync("dispose");
        await live.RunsFinishedAsync();

        probe.Lines().Should().ContainInOrder("start", "stop", "fired:0", "dispose");
        live.Runs.Should().BeEmpty("the arm was marked stopped before the pool stopped it, so its fire was dropped");
    }

    [Fact]
    public async Task A_trigger_whose_start_hangs_times_out_in_the_runner_and_is_stopped_in_the_pool_when_it_returns()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(transport);
        var live = rig.Live!;
        var probe = rig.NewProbe();
        var gate = rig.NewGate();
        var trigger = await rig.AddTriggerAsync(GatedStart, ("probe", probe.Path), ("gate", gate), ("fire", "true"));

        var pass = rig.SyncAsync();
        await probe.WaitForLineAsync("entered");
        await live.StartTime.WaitForTimerAsync(PooledBlockEngineRig.Guard);
        live.Clock.Advance(TimeSpan.FromSeconds(5));
        await pass;

        live.Runner.ArmFailures[trigger.TriggerId].Reason.Should().Be(TriggerArmFailureReason.TimedOut);
        probe.Lines().Should().Equal("entered");
        PooledBlockEngineRig.Open(gate);
        await probe.WaitForLineAsync("dispose");
        probe.Lines().Should().Equal("entered", "started", "fired", "stop", "dispose");
        await live.RunsFinishedAsync();
        live.Runs.Should().BeEmpty("the fire of the abandoned start was dropped");
    }

    [Fact]
    public async Task An_updated_assembly_s_trigger_is_re_armed_on_the_new_code_and_the_old_context_is_retired()
    {
        using var builds = new FixtureBuilds();
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(transport, (FixtureTypeId, builds.Copy("PluginForPool", appended: null)));
        var live = rig.Live!;
        var newer = rig.Owner(FixtureTypeId, builds.Copy("PluginForPool", appended: [0]), "2.0.0");
        var probes = new[] { rig.NewProbe(), rig.NewProbe() };
        foreach (var probe in probes)
        {
            await rig.AddTriggerAsync(Firing, ("probe", probe.Path), ("shared", "true"), ("watch-unload", "true"));
        }

        await rig.SyncAsync();
        SharedLines(probes).Should().Equal("shared:1", "shared:2");

        await rig.InstallPartsAsync(newer);
        await rig.SyncAsync();

        foreach (var probe in probes)
        {
            await probe.WaitForLineAsync("unloading");
            var lines = probe.Lines();
            lines.Where(line => line is "start" or "stop" or "dispose").Should().Equal("start", "stop", "dispose", "start");
            lines.Count(line => line == "unloading").Should().Be(1, "the old context was unloaded once its last arm closed");
            lines.ToList().IndexOf("unloading").Should().BeGreaterThan(lines.ToList().IndexOf("dispose"), "it was retired after its arm was disposed");
        }

        SharedLines(probes).Should().Equal("shared:1", "shared:1", "shared:2", "shared:2");
        ((PooledTriggerFactory)live.TriggerRegistry.Find(Firing)!).Owner.AssemblyPath.Should().Be(newer.AssemblyPath);
        live.Runner.ArmFailures.Should().BeEmpty();
    }

    [Fact]
    public async Task An_uninstall_stops_the_arms_and_releases_the_type()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(transport);
        var live = rig.Live!;
        var probe = rig.NewProbe();
        var trigger = await rig.AddTriggerAsync(Firing, ("probe", probe.Path), ("shared", "true"));
        await rig.SyncAsync();
        probe.Lines().Should().Contain("shared:1");

        await rig.UninstallAsync(FixtureTypeId);
        await rig.SyncAsync();

        live.TriggerRegistry.Find(Firing).Should().BeNull();
        probe.Lines().Where(line => line is "start" or "stop" or "dispose").Should().Equal("start", "stop", "dispose");
        live.Runner.ArmFailures[trigger.TriggerId].Reason.Should().Be(TriggerArmFailureReason.TypeNotRegistered);

        await rig.InstallPartsAsync(rig.Owner(FixtureTypeId, PooledBlockEngineRig.FixturePath, "1.0.0"));
        await rig.SyncAsync();

        probe.Lines().Count(line => line == "shared:1").Should().Be(2, "the released type loaded again with fresh statics");
        live.Runner.ArmFailures.Should().BeEmpty();
    }

    private static IReadOnlyList<string> SharedLines(IEnumerable<ProbeFile> probes) =>
        [.. probes.SelectMany(probe => probe.Lines()).Where(line => line.StartsWith("shared:", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
}

public sealed class PooledTriggerEndToEndTestsOverPipes() : PooledTriggerEndToEndTests(PoolTransport.Pipes)
{
    [Fact]
    public async Task Killing_the_pool_re_arms_the_trigger_after_the_relaunch_without_an_unarmed_alert()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(PoolTransport.Pipes);
        var live = rig.Live!;
        var probe = rig.NewProbe();
        await rig.AddTriggerAsync(Firing, ("probe", probe.Path));
        await rig.SyncAsync();
        await probe.WaitForLineAsync("start");
        live.StartSyncLoop();
        var first = await rig.Container.ReplicaAsync();

        var relaunched = await rig.KillAndAwaitRelaunchAsync();
        await probe.WaitForLineAsync("start", 2);
        await rig.SyncAsync();

        relaunched.ReplicaId.Should().NotBe(first.ReplicaId);
        live.Runner.ArmFailures.Should().BeEmpty("the relaunch re-armed the trigger");
        live.Clock.Advance(TriggerSyncRunner.ArmAlertMinimumAge);
        await live.ReconcileAlertsAsync();
        live.OpenArmAlerts.Should().BeEmpty("a relaunch is silent");
        probe.Lines().Count(line => line == "stop").Should().Be(0, "the killed process never ran the old arm's stop");
    }

    [Fact]
    public async Task A_kill_leaves_one_run_for_the_fire_of_each_process()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(PoolTransport.Pipes);
        var live = rig.Live!;
        var probe = rig.NewProbe();
        await rig.AddTriggerAsync(Firing, ("probe", probe.Path), ("fire", "start"), ("payload", "process"));
        await rig.SyncAsync();
        await live.WaitForRunsAsync(1);
        live.StartSyncLoop();
        var killed = await rig.Container.ReplicaAsync();

        var relaunched = await rig.KillAndAwaitRelaunchAsync();
        await live.WaitForRunsAsync(2);
        await live.RunsFinishedAsync();
        await rig.SyncAsync();

        relaunched.ProcessId.Should().NotBe(killed.ProcessId);
        live.Runs.Select(run => Convert.ToInt32(run.Fire!.Payload["process"])).Should().Equal(
            [killed.ProcessId, relaunched.ProcessId],
            "one run for the fire the killed process made before it died and one for the fire of the relaunched process");
        probe.Lines().Count(line => line == "stop").Should().Be(0, "the killed process never ran the old arm's stop");
    }
}

public sealed class PooledTriggerEndToEndTestsOverWebSocket() : PooledTriggerEndToEndTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task A_trigger_fires_from_the_connecting_process()
    {
        await using var rig = await PooledBlockEngineRig.StartLiveAsync(PoolTransport.WebSocket);
        var live = rig.Live!;
        var probe = rig.NewProbe();
        await rig.AddTriggerAsync(Firing, ("probe", probe.Path), ("fire", "start"), ("payload", "process"));

        await rig.SyncAsync();
        await live.WaitForRunsAsync(1);

        Convert.ToInt32(live.Runs.Should().ContainSingle().Which.Fire!.Payload["process"]).Should().Be(rig.Container.ConnectedProcess!.ProcessId);
    }
}
