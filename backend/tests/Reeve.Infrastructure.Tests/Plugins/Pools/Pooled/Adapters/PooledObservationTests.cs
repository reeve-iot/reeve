using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Adapters;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Adapters;

public sealed class PooledObservationTests
{
    private const string Observe = "observe";
    private const string Gap = "gap";
    private const string Create = "checkpoint-create";
    private const string Restore = "checkpoint-restore";

    private static readonly WorkloadInstanceRef Workload = new(Guid.Parse("0f3c8a54-7d21-4b6e-9a10-5c2e8d7b4f63"), "wl-1");

    private static readonly DateTimeOffset Moment = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

    public static TheoryData<string> Members => new(Observe, Gap, Create, Restore);

    public static TheoryData<string> Frames => new(Observe, Gap);

    private static PoolSessionOptions NoHeartbeats => new() { HeartbeatInterval = TimeSpan.FromDays(1), LivenessTimeout = TimeSpan.FromDays(3) };

    private static AdapterObservation Observation(string payload) =>
        new(Workload, Guid.Parse("a1b2c3d4-0000-4000-8000-000000000001"), 42, "vendor.frame", payload, "msg-7", Moment);

    private static async Task<PooledRig.RigInstance> StartedAsync(PooledRig rig, params (string Key, string Value)[] config)
    {
        var instance = rig.NewInstance(config);
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        return instance;
    }

    private static string GatePath(ProbeFile probe) => Path.Combine(Path.GetDirectoryName(probe.Path)!, "adapter.gate");

    private static string TargetOf(string member) => member switch
    {
        Observe => AdapterTargets.Observe,
        Gap => AdapterTargets.Gap,
        Create => AdapterTargets.CheckpointCreate,
        _ => AdapterTargets.CheckpointRestore,
    };

    private static string FirstLineOf(string member) => member switch
    {
        Observe => $"observation:observe:{Workload.InstanceId}|wl-1|a1b2c3d4-0000-4000-8000-000000000001|42|vendor.frame|{{}}|msg-7|2026-03-04T05:06:07.0000000+00:00",
        Gap => "observation:gap:ColdStart",
        Create => "checkpoint-create:wl-1",
        _ => "checkpoint-restore:wl-1:2",
    };

    private static ValueTask CallAsync(PooledPlugin plugin, string member, CancellationToken cancellationToken)
    {
        switch (member)
        {
            case Observe:
                return plugin.TryGetCapability<IAdapterObservationConsumer>()!.ObserveAsync(Observation("{}"), cancellationToken);
            case Gap:
                return plugin.TryGetCapability<IAdapterObservationConsumer>()!.OnObservationGapAsync(new AdapterObservationGap(Workload, ObservationGapReason.ColdStart), cancellationToken);
            case Create:
                return new ValueTask(plugin.TryGetCapability<IAdapterObservationCheckpointSource>()!.CreateCheckpointAsync(Workload, cancellationToken).AsTask());
            default:
                return plugin.TryGetCapability<IAdapterObservationCheckpointSource>()!.RestoreCheckpointAsync(Workload, "{}", cancellationToken);
        }
    }

    [Fact]
    public async Task A_proxy_exists_only_for_a_contract_the_pool_listed()
    {
        await using var rig = await PooledRig.StartAsync();
        var full = await StartedAsync(rig);
        var bare = rig.NewBareInstance();
        await bare.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the bare instance to start");
        var notStarted = rig.NewInstance();

        full.Plugin.TryGetCapability<IAdapterObservationConsumer>().Should().BeOfType<PooledObservationConsumer>().And.BeSameAs(full.Plugin.TryGetCapability<IAdapterObservationConsumer>());
        full.Plugin.TryGetCapability<IAdapterObservationCheckpointSource>().Should().BeOfType<PooledCheckpointSource>().And.BeSameAs(full.Plugin.TryGetCapability<IAdapterObservationCheckpointSource>());
        bare.Plugin.TryGetCapability<IAdapterObservationConsumer>().Should().BeNull();
        bare.Plugin.TryGetCapability<IAdapterObservationCheckpointSource>().Should().BeNull();
        notStarted.Plugin.TryGetCapability<IAdapterObservationConsumer>().Should().BeNull();
        notStarted.Plugin.TryGetCapability<IAdapterObservationCheckpointSource>().Should().BeNull();
    }

    [Fact]
    public async Task An_observation_reaches_the_consumer_member_by_member()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path));
        const string payload = """{ "a" :  1,"b":[ ],"c":"é" }""";
        var observation = Observation(payload);

        await instance.Plugin.TryGetCapability<IAdapterObservationConsumer>()!.ObserveAsync(observation, CancellationToken.None).AsTask().GuardedAsync("the observation");

        probe.Lines().Should().Contain($"observation:observe:{Workload.InstanceId}|wl-1|a1b2c3d4-0000-4000-8000-000000000001|42|vendor.frame|{payload}|msg-7|2026-03-04T05:06:07.0000000+00:00");
        rig.Calls.RequestsTo<ObserveRequest>(AdapterTargets.Observe).Should().Equal(new ObserveRequest(instance.InstanceId, AdapterObservationWireMapping.ToWire(observation)));
        rig.Calls.OptionsOf(AdapterTargets.Observe).Single().Deadline.Should().Be(PoolDeadlines.Call);
    }

    [Theory]
    [InlineData(ObservationGapReason.ColdStart)]
    [InlineData(ObservationGapReason.OwnerIncomplete)]
    [InlineData(ObservationGapReason.ObserverFailed)]
    public async Task A_gap_reaches_the_consumer_with_its_reason(ObservationGapReason reason)
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path));

        await instance.Plugin.TryGetCapability<IAdapterObservationConsumer>()!.OnObservationGapAsync(new AdapterObservationGap(Workload, reason), CancellationToken.None).AsTask().GuardedAsync("the gap notice");

        probe.Lines().Should().Contain($"observation:gap:{reason}");
        rig.Calls.RequestsTo<ObservationGapRequest>(AdapterTargets.Gap).Should().Equal(new ObservationGapRequest(instance.InstanceId, Workload, AdapterObservationWireMapping.ToWire(reason)));
        rig.Calls.OptionsOf(AdapterTargets.Gap).Single().Deadline.Should().Be(PoolDeadlines.Call);
    }

    [Fact]
    public async Task A_checkpoint_is_created_and_restored_with_its_exact_text()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path), ("checkpoint", "complete"));
        var source = instance.Plugin.TryGetCapability<IAdapterObservationCheckpointSource>()!;
        const string json = """{ "state" :  [1, 2 ],"c":"é" }""";

        var created = await source.CreateCheckpointAsync(Workload, CancellationToken.None).AsTask().GuardedAsync("the checkpoint create");
        await source.RestoreCheckpointAsync(Workload, json, CancellationToken.None).AsTask().GuardedAsync("the checkpoint restore");

        created.Should().Be(new AdapterObservationCheckpoint("{\"fixture\":true}", true));
        probe.Lines().Should().Contain("checkpoint-create:wl-1");
        probe.Lines().Should().Contain($"checkpoint-restore:wl-1:{json.Length}");
        rig.Calls.RequestsTo<CheckpointRestoreRequest>(AdapterTargets.CheckpointRestore).Should().Equal(new CheckpointRestoreRequest(instance.InstanceId, Workload, json));
    }

    [Fact]
    public async Task A_plugin_without_a_checkpoint_answers_null()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);

        var created = await instance.Plugin.TryGetCapability<IAdapterObservationCheckpointSource>()!.CreateCheckpointAsync(Workload, CancellationToken.None).AsTask().GuardedAsync("the checkpoint create");

        created.Should().BeNull();
    }

    [Fact]
    public async Task The_observed_kinds_and_telemetry_come_from_the_facts_without_a_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("observed-kinds", "reading,vendor.frame"), ("observed-telemetry", "5"));
        var consumer = instance.Plugin.TryGetCapability<IAdapterObservationConsumer>()!;
        var before = rig.Calls.Targets.Count;

        var kinds = consumer.ObservedDataKinds;
        var telemetry = consumer.ObservedTelemetry;

        kinds.Should().BeEquivalentTo(["reading", "vendor.frame"]);
        kinds.Should().BeSameAs(consumer.ObservedDataKinds);
        telemetry.Should().Be(ObservedTelemetry.State | ObservedTelemetry.Snapshot);
        rig.Calls.Targets.Should().HaveCount(before);
    }

    [Fact]
    public async Task An_operator_s_longer_handover_timeout_reaches_the_checkpoint_calls()
    {
        await using var rig = await PooledRig.StartAsync();
        var budgets = PooledTestBudgets.With(new WorkloadObservationReplicationOptions { HandoverDrainTimeoutSeconds = 45 });
        var instance = rig.NewInstance(budgets);
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        var source = instance.Plugin.TryGetCapability<IAdapterObservationCheckpointSource>()!;

        await source.CreateCheckpointAsync(Workload, CancellationToken.None).AsTask().GuardedAsync("the checkpoint create");
        await source.RestoreCheckpointAsync(Workload, "{}", CancellationToken.None).AsTask().GuardedAsync("the checkpoint restore");

        rig.Calls.OptionsOf(AdapterTargets.CheckpointCreate).Single().Deadline.Should().Be(TimeSpan.FromSeconds(55));
        rig.Calls.OptionsOf(AdapterTargets.CheckpointRestore).Single().Deadline.Should().Be(TimeSpan.FromSeconds(55));
    }

    [Fact]
    public async Task The_default_handover_timeout_gives_the_checkpoint_calls_thirty_seconds()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        var source = instance.Plugin.TryGetCapability<IAdapterObservationCheckpointSource>()!;

        await source.CreateCheckpointAsync(Workload, CancellationToken.None).AsTask().GuardedAsync("the checkpoint create");
        await source.RestoreCheckpointAsync(Workload, "{}", CancellationToken.None).AsTask().GuardedAsync("the checkpoint restore");

        rig.Calls.OptionsOf(AdapterTargets.CheckpointCreate).Single().Deadline.Should().Be(PoolDeadlines.Call);
        rig.Calls.OptionsOf(AdapterTargets.CheckpointRestore).Single().Deadline.Should().Be(PoolDeadlines.Call);
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_plugin_that_throws_throws_the_plugin_failure(string member)
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("observe", "throw"), ("checkpoint", "throw"));

        var call = async () => await CallAsync(instance.Plugin, member, CancellationToken.None);

        var failure = (await call.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the call to fail")).Which;
        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
    }

    [Theory]
    [MemberData(nameof(Frames))]
    public async Task An_observe_that_hangs_ends_after_the_call_deadline(string member)
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("observe", "wait"), ("adapter-gate", GatePath(probe)), ("probe", probe.Path));
        var armed = rig.Time.CreatedCount(PoolDeadlines.Call);

        var call = CallAsync(instance.Plugin, member, CancellationToken.None).AsTask();
        await probe.WaitForLineAsync(FirstLineOf(member)).GuardedAsync("the plugin to start the call");
        await rig.Time.WaitForTimerAsync(PoolDeadlines.Call, armed + 1).GuardedAsync("the call deadline to be armed");
        rig.Time.Advance(PoolDeadlines.Call - TimeSpan.FromMilliseconds(1));
        call.IsCompleted.Should().BeFalse("the call must still be waiting for the plugin just before its deadline");
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        await call.Invoking(task => task).Should().ThrowAsync<TimeoutException>().GuardedAsync("the call to end at its deadline");
        rig.Calls.OptionsOf(TargetOf(member)).Single().Deadline.Should().Be(PoolDeadlines.Call);
    }

    [Fact]
    public async Task A_payload_that_does_not_fit_the_frame_once_escaped_is_refused_as_too_large()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path));
        var payload = new string('"', 200_000);
        payload.Length.Should().BeLessThan(PoolFrameCodec.MaxFrameBytes, "the payload alone fits a frame, only its escaped form does not");

        var call = async () => await instance.Plugin.TryGetCapability<IAdapterObservationConsumer>()!.ObserveAsync(Observation(payload), CancellationToken.None);

        var failure = (await call.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the observation to be refused")).Which;
        failure.Code.Should().Be(PoolCallCodes.RequestTooLarge);
        failure.Message.Should().NotContain(new string('"', 100));
        probe.Lines().Should().NotContain(line => line.StartsWith("observation:", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task After_the_pool_is_lost_each_member_fails_without_a_call(string member)
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        await rig.LoseReplica().GuardedAsync("the replica to be lost");
        var before = rig.Calls.Targets.Count;

        var call = async () => await CallAsync(instance.Plugin, member, CancellationToken.None);

        (await call.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the call to fail")).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        rig.Calls.Targets.Should().HaveCount(before);
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_call_cancels_only_with_its_caller_s_token(string member)
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("observe", "wait"), ("checkpoint", "wait"), ("adapter-gate", GatePath(probe)), ("probe", probe.Path));
        using var cancel = new CancellationTokenSource();

        var call = CallAsync(instance.Plugin, member, cancel.Token).AsTask();
        await probe.WaitForLineAsync(FirstLineOf(member)).GuardedAsync("the plugin to start the call");
        await cancel.CancelAsync();

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => call).GuardedAsync("the call to end with the caller's token");
        failure.Should().BeAssignableTo<OperationCanceledException>().And.NotBeOfType<TimeoutException>();

        await File.WriteAllTextAsync(GatePath(probe), "released");
        if (member == Restore)
        {
            await probe.WaitForLineAsync($"checkpoint-restored:{Workload.WorkloadId}").GuardedAsync("the abandoned restore to finish");
        }
    }
}
