using System.Collections.Concurrent;
using Reeve.Adapters.Protocol;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class InProcessWorkloadCommandAwaiter : IWorkloadCommandAwaiter
{
    private readonly ConcurrentDictionary<WaiterKey, Waiter> _waiters = new();

    public int PendingCount => _waiters.Count;

    public IWorkloadCommandWaiter RegisterWaiter(Guid instanceId, Guid correlationId)
    {
        var key = new WaiterKey(instanceId, correlationId);
        var waiter = new Waiter(this, key);

        _waiters.AddOrUpdate(
            key,
            waiter,
            (_, existing) =>
            {
                existing.TrySetCanceled();
                return waiter;
            });

        return waiter;
    }

    public bool TryComplete(Guid instanceId, AdapterCommandResponse response)
    {
        var key = new WaiterKey(instanceId, response.CorrelationId);
        return _waiters.TryGetValue(key, out var waiter) && waiter.TrySetResult(response);
    }

    private void Remove(WaiterKey key, Waiter waiter) =>
        ((ICollection<KeyValuePair<WaiterKey, Waiter>>)_waiters)
            .Remove(new KeyValuePair<WaiterKey, Waiter>(key, waiter));

    private readonly record struct WaiterKey(Guid InstanceId, Guid CorrelationId);

    private sealed class Waiter(InProcessWorkloadCommandAwaiter owner, WaiterKey key) : IWorkloadCommandWaiter
    {
        private readonly TaskCompletionSource<AdapterCommandResponse> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _disposed;

        public Task<AdapterCommandResponse> Completion => _tcs.Task;

        public bool TrySetResult(AdapterCommandResponse response) => _tcs.TrySetResult(response);

        public void TrySetCanceled() => _tcs.TrySetCanceled();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            owner.Remove(key, this);
        }
    }
}
