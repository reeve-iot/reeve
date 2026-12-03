using AwesomeAssertions;
using Reeve.PluginHost.Instances;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledRigDisposalTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Disposing_the_rig_waits_for_a_slow_stop_beside_an_instance_whose_stop_hangs()
    {
        var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var gate = Path.Combine(Path.GetDirectoryName(probe.Path)!, "stop.gate");
        Task? disposing = null;
        try
        {
            var hung = rig.NewInstance(("probe", probe.Path), ("stop", "hang"));
            var slow = rig.NewInstance(("probe", probe.Path), ("stop", "block:" + gate));
            await hung.Plugin.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
            await slow.Plugin.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
            var ended = rig.Host.WhenCopyEnded(slow.InstanceId);
            var timers = rig.HostTime.CreatedCount(PoolInstanceHost.ShutdownBudget);

            disposing = rig.DisposeAsync().AsTask();
            await rig.HostTime.WaitForTimerAsync(PoolInstanceHost.ShutdownBudget, timers + 1).WaitAsync(HangGuard);
            await File.WriteAllTextAsync(gate, "released by the test");
            await disposing.WaitAsync(HangGuard);

            ended.IsCompleted.Should().BeTrue("the rig deletes nothing before the copy that overran its stop budget has ended");
        }
        finally
        {
            if (disposing is null)
            {
                await File.WriteAllTextAsync(gate, "released by the test");
                disposing = rig.DisposeAsync().AsTask();
            }

            await disposing.WaitAsync(HangGuard);
        }
    }
}
