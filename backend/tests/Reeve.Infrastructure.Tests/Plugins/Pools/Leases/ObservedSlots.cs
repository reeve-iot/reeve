using Reeve.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

internal sealed record SlotEvent(int Sequence, string Kind, string Key, string Outcome, IReadOnlyCollection<int> ExitedProcessIds, DateTimeOffset At);

internal sealed class ObservedSlots(FakeSlots inner, Func<IReadOnlyCollection<int>> exitedProcesses, TimeProvider time) : IClusterSlots
{
    private readonly Lock gate = new();
    private readonly List<SlotEvent> events = [];
    private readonly List<(Func<IReadOnlyList<SlotEvent>, bool> Condition, TaskCompletionSource Signal)> waiters = [];

    public IReadOnlyList<SlotEvent> Events
    {
        get
        {
            lock (gate)
            {
                return [.. events];
            }
        }
    }

    public async Task<SlotAcquireResult> AcquireAsync(string key, string id, int limit, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        var result = await inner.AcquireAsync(key, id, limit, ttl, cancellationToken);
        Record("acquire", key, result.GetType().Name, []);
        return result;
    }

    public async Task<SlotRenewResult> RenewAsync(string key, string id, Guid token, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        var result = await inner.RenewAsync(key, id, token, ttl, cancellationToken);
        Record("renew", key, result.ToString(), []);
        return result;
    }

    public async Task<bool> ReleaseAsync(string key, string id, Guid? token, CancellationToken cancellationToken = default)
    {
        var exited = exitedProcesses();
        var released = await inner.ReleaseAsync(key, id, token, cancellationToken);
        Record("release", key, released.ToString(), exited);
        return released;
    }

    public Task<IReadOnlyList<SlotHolder>> ReadHoldersAsync(string key, CancellationToken cancellationToken = default) =>
        ((IClusterSlots)inner).ReadHoldersAsync(key, cancellationToken);

    public Task WhenReleasedAsync(string key, int count = 1) =>
        WhenAsync($"{count} release(s) of the slot {key}", list => list.Count(slot => slot.Kind == "release" && slot.Key == key) >= count);

    public IReadOnlyList<(string Key, DateTimeOffset AcquiredAt)> Held()
    {
        lock (gate)
        {
            return events
                .Where(slot => slot.Kind == "acquire" && slot.Outcome == "Acquired")
                .GroupBy(slot => slot.Key)
                .Select(group => group.Last())
                .Where(acquired => !events.Any(slot => slot.Kind == "release" && slot.Key == acquired.Key && slot.Sequence > acquired.Sequence))
                .Select(acquired => (acquired.Key, acquired.At))
                .ToList();
        }
    }

    public Task WhenRenewedOrReleasedAsync(string key, int renewals) =>
        WhenAsync($"{renewals} renewal(s) or the release of the slot {key}", list =>
        {
            var acquired = list.LastOrDefault(slot => slot.Kind == "acquire" && slot.Key == key && slot.Outcome == "Acquired");
            var after = list.Where(slot => slot.Key == key && slot.Sequence > (acquired?.Sequence ?? 0)).ToList();
            return after.Any(slot => slot.Kind == "release") || after.Count(slot => slot.Kind == "renew" && slot.Outcome == "Renewed") >= renewals;
        });

    public Task WhenAttemptedAsync(string key, int count) =>
        WhenAsync($"{count} acquire attempt(s) of the slot {key}", list => list.Count(slot => slot.Kind == "acquire" && slot.Key == key) >= count);

    public async Task WhenAsync(string waitedFor, Func<IReadOnlyList<SlotEvent>, bool> condition)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (condition(events))
            {
                return;
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((condition, signal));
        }

        try
        {
            await signal.Task.WaitAsync(LeaseCluster.Guard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Waited {LeaseCluster.Guard.TotalSeconds:0} s for {waitedFor}; the slot table saw: [{string.Join(", ", Events.Select(slot => $"{slot.Sequence}:{slot.Kind}:{slot.Outcome}"))}]");
        }
    }

    private void Record(string kind, string key, string outcome, IReadOnlyCollection<int> exited)
    {
        lock (gate)
        {
            events.Add(new SlotEvent(events.Count + 1, kind, key, outcome, exited, time.GetUtcNow()));
            foreach (var waiter in waiters.Where(waiter => waiter.Condition(events)).ToList())
            {
                waiters.Remove(waiter);
                waiter.Signal.TrySetResult();
            }
        }
    }
}
