using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginHost.Instances;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledRigDisposalTests
{
    [Fact]
    public async Task Disposing_the_rig_deletes_nothing_before_a_copy_that_overran_its_budget_has_ended()
    {
        var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? disposing = null;
        try
        {
            var hung = rig.NewInstance(("probe", probe.Path), ("stop", "hang"));
            var slow = rig.NewInstance(("probe", probe.Path), ("dispose-emit", "event"));
            slow.Events.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    entered.TrySetResult();
                    return release.Task;
                });
            await hung.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the hung instance to start");
            await slow.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the slow instance to start");
            var ended = rig.Host.WhenCopyEnded(slow.InstanceId);
            var timers = rig.HostTime.CreatedCount(PoolInstanceHost.ShutdownBudget);

            disposing = rig.DisposeAsync().AsTask();
            await entered.Task.GuardedAsync("the slow copy to be held in its dispose by the test");
            await rig.HostTime.WaitForTimerAsync(PoolInstanceHost.ShutdownBudget, timers + 1).GuardedAsync("the shutdown budget to start");
            await rig.AwaitingCopies.GuardedAsync("the rig to wait for the copy that overran its budget");

            File.Exists(probe.Path).Should().BeTrue("nothing the copy still writes is deleted while it runs");
            ended.IsCompleted.Should().BeFalse("only the test releases the copy");
            release.SetResult();
            await ended.GuardedAsync("the slow copy to end");
            await disposing.GuardedAsync("the rig to finish disposing");
        }
        finally
        {
            release.TrySetResult();
            disposing ??= rig.DisposeAsync().AsTask();
            await disposing.GuardedAsync("the rig to finish disposing");
        }
    }
}
