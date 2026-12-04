using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class DrainEndpointsTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    public static TheoryData<string> Targets => new(DrainTargets.Capture, DrainTargets.Restore);

    private static async Task<Guid> CreatedAsync(PoolRig rig, ProbeFile probe, params (string Key, string Value)[] config)
    {
        var instance = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(instance, probe, config));
        return instance;
    }

    private static Task<DrainState> CaptureAsync(PoolRig rig, Guid instance) =>
        rig.CallAsync(DrainTargets.Capture, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.DrainState, null, CancellationToken.None);

    private static Task<PoolEmpty> RestoreAsync(PoolRig rig, Guid instance, byte[] state) =>
        rig.CallAsync(DrainTargets.Restore, new DrainRestoreRequest(instance, state), PoolPluginJson.Default.DrainRestoreRequest, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);

    private static Task CallOf(PoolRig rig, string target, Guid instance) => target == DrainTargets.Capture ? CaptureAsync(rig, instance) : RestoreAsync(rig, instance, [1]);

    [Fact]
    public async Task A_captured_state_is_the_plugin_s_bytes()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe, ("drain", "state"));

        var answer = await Guarded.For(CaptureAsync(rig, instance), "the capture");

        answer.State.Should().Equal(1, 2, 3);
        probe.Lines().Should().Contain("drain-capture");
    }

    [Fact]
    public async Task A_plugin_without_state_answers_null()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, rig.NewProbe());

        var answer = await Guarded.For(CaptureAsync(rig, instance), "the capture");

        answer.State.Should().BeNull();
    }

    [Fact]
    public async Task A_restore_hands_the_plugin_the_exact_bytes()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        byte[] state = [0, 255, 7, 128, 62, 63];

        await Guarded.For(RestoreAsync(rig, instance, state), "the restore");

        probe.Lines().Should().Contain("drain-restore:6:00FF07803E3F");
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_plugin_that_throws_is_answered_as_a_plugin_failure(string target)
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, rig.NewProbe(), ("drain", "throw"), ("drain-restore", "throw"));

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
