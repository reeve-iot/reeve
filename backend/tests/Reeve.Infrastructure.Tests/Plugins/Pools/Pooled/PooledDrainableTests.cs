using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginAbstractions.Reload;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledDrainableTests
{
    private static PoolSessionOptions NoHeartbeats => new() { HeartbeatInterval = TimeSpan.FromDays(1), LivenessTimeout = TimeSpan.FromDays(3) };

    private static async Task<PooledRig.RigInstance> StartedAsync(PooledRig rig, params (string Key, string Value)[] config)
    {
        var instance = rig.NewInstance(config);
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        return instance;
    }

    private static string GatePath(ProbeFile probe) => Path.Combine(Path.GetDirectoryName(probe.Path)!, "drain.gate");

    [Fact]
    public async Task A_pooled_plugin_that_lists_drain_exposes_it_and_one_that_does_not_exposes_none()
    {
        await using var rig = await PooledRig.StartAsync();
        var full = await StartedAsync(rig);
        var bare = rig.NewBareInstance();
        await bare.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the bare instance to start");
        var notStarted = rig.NewInstance();

        full.Plugin.TryGetCapability<IPluginDrainable>().Should().BeOfType<PooledDrainable>().And.BeSameAs(full.Plugin.TryGetCapability<IPluginDrainable>());
        full.Plugin.Has(InstanceContracts.Drain).Should().BeTrue();
        bare.Plugin.TryGetCapability<IPluginDrainable>().Should().BeNull();
        bare.Plugin.Has(InstanceContracts.Drain).Should().BeFalse();
        notStarted.Plugin.TryGetCapability<IPluginDrainable>().Should().BeNull();
    }

    [Fact]
    public async Task A_capture_returns_the_plugin_s_bytes_and_a_restore_hands_them_back_under_the_instance_as_owner()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path), ("drain", "state"));
        var drainable = instance.Plugin.TryGetCapability<IPluginDrainable>()!;

        var state = await drainable.CaptureStateAsync(CancellationToken.None).GuardedAsync("the capture");
        await drainable.RestoreStateAsync(state!, CancellationToken.None).GuardedAsync("the restore");

        state.Should().Equal(1, 2, 3);
        probe.Lines().Should().Contain("drain-restore:3:010203");
        rig.Calls.OwnersOf(DrainTargets.Capture).Should().Equal(PoolOwners.Instance(instance.InstanceId));
        rig.Calls.OwnersOf(DrainTargets.Restore).Should().Equal(PoolOwners.Instance(instance.InstanceId));
    }

    [Fact]
    public async Task A_plugin_without_state_captures_null()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);

        var state = await instance.Plugin.TryGetCapability<IPluginDrainable>()!.CaptureStateAsync(CancellationToken.None).GuardedAsync("the capture");

        state.Should().BeNull();
    }

    [Fact]
    public async Task A_capture_carries_the_deadline_over_the_capture_budget_and_cancels_with_its_caller_s_token()
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("drain", "wait"), ("drain-gate", GatePath(probe)), ("probe", probe.Path));
        using var caller = new CancellationTokenSource();

        var capture = instance.Plugin.TryGetCapability<IPluginDrainable>()!.CaptureStateAsync(caller.Token);
        await probe.WaitForLineAsync("drain-capture").GuardedAsync("the plugin to start the capture");
        rig.Calls.OptionsOf(DrainTargets.Capture).Single().Deadline.Should().Be(PooledDeadlines.Over(PluginInstanceManager.DrainCaptureBudget));
        capture.IsCompleted.Should().BeFalse("the capture waits for the plugin until its caller gives up");
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture).GuardedAsync("the capture to end with its caller's token");
    }

    [Fact]
    public async Task A_restore_that_hangs_ends_after_the_call_deadline()
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("drain-restore", "wait"), ("drain-gate", GatePath(probe)), ("probe", probe.Path));
        var armed = rig.Time.CreatedCount(PoolDeadlines.Call);

        var restore = instance.Plugin.TryGetCapability<IPluginDrainable>()!.RestoreStateAsync([1, 2, 3], CancellationToken.None);
        await probe.WaitForLineAsync("drain-restore:3:010203").GuardedAsync("the plugin to start the restore");
        await rig.Time.WaitForTimerAsync(PoolDeadlines.Call, armed + 1).GuardedAsync("the call deadline to be armed");
        rig.Time.Advance(PoolDeadlines.Call - TimeSpan.FromMilliseconds(1));
        restore.IsCompleted.Should().BeFalse("the restore must still be waiting for the plugin just before its deadline");
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        await restore.Invoking(task => task).Should().ThrowAsync<TimeoutException>().GuardedAsync("the restore to end at its deadline");
        rig.Calls.OptionsOf(DrainTargets.Restore).Single().Deadline.Should().Be(PoolDeadlines.Call);
    }

    [Fact]
    public async Task A_state_that_does_not_fit_the_frame_once_encoded_is_refused_as_too_large_without_reaching_the_plugin()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path));
        var state = new byte[PoolFrameCodec.MaxFrameBytes * 3 / 4 + 1];

        var restore = async () => await instance.Plugin.TryGetCapability<IPluginDrainable>()!.RestoreStateAsync(state, CancellationToken.None);

        var failure = (await restore.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the restore to be refused")).Which;
        failure.Code.Should().Be(PoolCallCodes.RequestTooLarge);
        probe.Lines().Should().NotContain(line => line.StartsWith("drain-restore", StringComparison.Ordinal));
    }

    [Fact]
    public async Task After_the_pool_is_lost_the_capture_and_the_restore_fail_without_a_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        var drainable = instance.Plugin.TryGetCapability<IPluginDrainable>()!;
        await rig.LoseReplica().GuardedAsync("the replica to be lost");
        var before = rig.Calls.Targets.Count;

        var capture = async () => await drainable.CaptureStateAsync(CancellationToken.None);
        var restore = async () => await drainable.RestoreStateAsync([1], CancellationToken.None);

        (await capture.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the capture to fail")).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        (await restore.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the restore to fail")).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        rig.Calls.Targets.Should().HaveCount(before);
    }
}
