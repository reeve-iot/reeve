using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class ObservationEndpointsTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly WorkloadInstanceRef Workload = new(Guid.Parse("0f3c8a54-7d21-4b6e-9a10-5c2e8d7b4f63"), "wl-1");

    private static readonly DateTimeOffset Moment = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

    public static TheoryData<string> Targets => new(AdapterTargets.Observe, AdapterTargets.Gap, AdapterTargets.CheckpointCreate, AdapterTargets.CheckpointRestore);

    private static async Task<Guid> CreatedAsync(PoolRig rig, ProbeFile probe, params (string Key, string Value)[] config)
    {
        var instance = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(instance, probe, config));
        return instance;
    }

    private static Task<PoolEmpty> ObserveAsync(PoolRig rig, Guid instance, ObservationWire observation) =>
        rig.CallAsync(AdapterTargets.Observe, new ObserveRequest(instance, observation), PoolPluginJson.Default.ObserveRequest, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);

    private static Task<PoolEmpty> GapAsync(PoolRig rig, Guid instance, ObservationGapReasonWire reason) =>
        rig.CallAsync(AdapterTargets.Gap, new ObservationGapRequest(instance, Workload, reason), PoolPluginJson.Default.ObservationGapRequest, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);

    private static Task<CheckpointAnswer> CreateCheckpointAsync(PoolRig rig, Guid instance) =>
        rig.CallAsync(AdapterTargets.CheckpointCreate, new CheckpointRequest(instance, Workload), PoolPluginJson.Default.CheckpointRequest, PoolPluginJson.Default.CheckpointAnswer, null, CancellationToken.None);

    private static Task<PoolEmpty> RestoreCheckpointAsync(PoolRig rig, Guid instance, string json) =>
        rig.CallAsync(AdapterTargets.CheckpointRestore, new CheckpointRestoreRequest(instance, Workload, json), PoolPluginJson.Default.CheckpointRestoreRequest, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);

    private static Task CallOf(PoolRig rig, string target, Guid instance) => target switch
    {
        AdapterTargets.Observe => ObserveAsync(rig, instance, Observation("{}")),
        AdapterTargets.Gap => GapAsync(rig, instance, ObservationGapReasonWire.ColdStart),
        AdapterTargets.CheckpointCreate => CreateCheckpointAsync(rig, instance),
        _ => RestoreCheckpointAsync(rig, instance, "{}"),
    };

    private static ObservationWire Observation(string payload) =>
        new(Workload, Guid.Parse("a1b2c3d4-0000-4000-8000-000000000001"), 42, "vendor.frame", payload, "msg-7", Moment);

    [Fact]
    public async Task An_observation_reaches_the_consumer_member_by_member()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        const string payload = """{ "a" :  1,"b":[ ],"c":"é" }""";

        await Guarded.For(ObserveAsync(rig, instance, Observation(payload)), "the observation");

        probe.Lines().Should().Contain($"observation:observe:{Workload.InstanceId}|wl-1|a1b2c3d4-0000-4000-8000-000000000001|42|vendor.frame|{payload}|msg-7|2026-03-04T05:06:07.0000000+00:00");
    }

    [Fact]
    public async Task A_gap_reaches_the_consumer_with_its_reason()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);

        await Guarded.For(GapAsync(rig, instance, ObservationGapReasonWire.ObserverFailed), "the gap notice");

        probe.Lines().Should().Contain("observation:gap:ObserverFailed");
    }

    [Fact]
    public async Task A_checkpoint_is_created_and_restored_with_its_exact_text()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe, ("checkpoint", "complete"));
        const string json = """{ "state" :  [1, 2 ],"c":"é" }""";

        var created = await Guarded.For(CreateCheckpointAsync(rig, instance), "the checkpoint create");
        await Guarded.For(RestoreCheckpointAsync(rig, instance, json), "the checkpoint restore");

        created.Should().Be(new CheckpointAnswer(new CheckpointWire("{\"fixture\":true}", true)));
        probe.Lines().Should().Contain("checkpoint-create:wl-1");
        probe.Lines().Should().Contain($"checkpoint-restore:wl-1:{json.Length}");
    }

    [Fact]
    public async Task A_plugin_without_a_checkpoint_answers_null()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, rig.NewProbe());

        var created = await Guarded.For(CreateCheckpointAsync(rig, instance), "the checkpoint create");

        created.Checkpoint.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_consumer_that_throws_is_answered_as_a_plugin_failure(string target)
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, rig.NewProbe(), ("observe", "throw"), ("checkpoint", "throw"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, instance)).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Match("*refused*");
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_of_a_contract_the_instance_lacks_answers_capability_missing(string target)
    {
        await using var rig = await PoolRig.StartAsync();
        var bare = Guid.NewGuid();
        await rig.CreateAsync(rig.BareCreateRequest(bare));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, bare)).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.CapabilityMissing);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_naming_an_instance_the_pool_does_not_have_answers_instance_unknown(string target)
    {
        await using var rig = await PoolRig.StartAsync();

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, Guid.NewGuid())).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }
}
