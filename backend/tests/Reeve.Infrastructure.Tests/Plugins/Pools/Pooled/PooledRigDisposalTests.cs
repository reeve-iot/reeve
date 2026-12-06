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
        Task? disposing = null;
        try
        {
            var hung = rig.NewInstance(("probe", probe.Path), ("stop", "hang"));
            var slow = rig.NewInstance(("probe", probe.Path), ("dispose-emit", "event"));
            slow.Events.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(_ => release.Task);
            await hung.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the hung instance to start");
            await slow.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the slow instance to start");
            var ended = rig.Host.WhenCopyEnded(slow.InstanceId);
            var timers = rig.HostTime.CreatedCount(PoolInstanceHost.ShutdownBudget);

            disposing = rig.DisposeAsync().AsTask();
            await rig.HostTime.WaitForTimerAsync(PoolInstanceHost.ShutdownBudget, timers + 1).GuardedAsync("the shutdown budget to start");

            ended.IsCompleted.Should().BeFalse("only the test releases the copy");
            disposing.IsCompleted.Should().BeFalse("the rig waits for the copy that overran its budget");
            release.SetResult();
            await ended.GuardedAsync("the slow copy to end");
            await disposing.GuardedAsync("the rig to finish disposing");
            rig.CopiesEndedBeforeTeardown.Should().BeTrue("the rig deletes nothing a copy still writes before every copy has ended");
        }
        finally
        {
            release.TrySetResult();
            disposing ??= rig.DisposeAsync().AsTask();
            await disposing.GuardedAsync("the rig to finish disposing");
        }
    }
}
