using Microsoft.Extensions.Logging;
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

    public static async Task WhenLoggedAsync(this LeaseReplica replica, LogLevel level, string fragment, string waitedFor)
    {
        try
        {
            await replica.Logs.WhenLoggedAsync((entryLevel, message) => entryLevel == level && message.Contains(fragment, StringComparison.Ordinal)).WaitAsync(LeaseCluster.Guard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Waited {LeaseCluster.Guard.TotalSeconds:0} s for {waitedFor}; {replica.Name} logged: [{LoggedBy(replica)}]");
        }
    }

    public static async Task WhenReleasedAsync(this ObservedSlots slots, string key, LeaseReplica replica, string waitedFor)
    {
        try
        {
            await slots.WhenReleasedAsync(key);
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException($"{exception.Message}; this was the wait for {waitedFor}; {replica.Name} logged: [{LoggedBy(replica)}]", exception);
        }
    }

    private static string LoggedBy(LeaseReplica replica) =>
        string.Join(" | ", replica.Logs.Entries.Select(entry => $"{entry.Level}: {entry.Message}").Concat(replica.LeaseLogger.Entries.Select(entry => $"{entry.Level}: {entry.Message}")));
}
