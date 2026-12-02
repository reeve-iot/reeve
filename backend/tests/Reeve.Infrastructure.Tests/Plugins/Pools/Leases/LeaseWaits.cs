using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

internal static class LeaseWaits
{
    public static async Task WaitForAsync(this ProbeFile probe, string line, string waitedFor, int count = 1)
    {
        try
        {
            await probe.WaitForLineAsync(line, count).WaitAsync(LeaseCluster.Guard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Waited {LeaseCluster.Guard.TotalSeconds:0} s for {waitedFor} (probe line '{line}' x{count}); the probe holds: [{string.Join(", ", probe.Lines())}]");
        }
    }

    public static async Task<T> GuardedAsync<T>(this Task<T> task, string waitedFor)
    {
        try
        {
            return await task.WaitAsync(LeaseCluster.Guard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Waited {LeaseCluster.Guard.TotalSeconds:0} s for {waitedFor}.");
        }
    }

    public static async Task GuardedAsync(this Task task, string waitedFor)
    {
        try
        {
            await task.WaitAsync(LeaseCluster.Guard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Waited {LeaseCluster.Guard.TotalSeconds:0} s for {waitedFor}.");
        }
    }
}
