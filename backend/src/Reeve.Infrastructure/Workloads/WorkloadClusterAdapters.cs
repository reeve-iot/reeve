using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads;

public sealed class WorkloadClusterBus : IWorkloadClusterBus
{
    private readonly Lazy<IClusterBus> bus;

    public WorkloadClusterBus(Lazy<IClusterBus> bus) => this.bus = bus;

    public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
        => bus.Value.PublishAsync(channel, payload, cancellationToken);

    public IDisposable Subscribe<T>(
        string channel,
        Func<T, CancellationToken, Task> handler,
        Func<CancellationToken, Task>? onReconcile = null)
        => bus.Value.Subscribe(channel, handler, onReconcile);
}

public sealed class WorkloadLockProvider(IClusterMutexProvider mutexes) : IWorkloadLockProvider
{
    public async Task<IWorkloadLock?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
    {
        var held = await mutexes.TryAcquireAsync(lockKey, cancellationToken).ConfigureAwait(false);
        return held is null ? null : new HeldLock(held);
    }

    private sealed class HeldLock(IClusterMutex inner) : IWorkloadLock
    {
        public Task<bool> IsValidAsync(CancellationToken cancellationToken = default)
            => inner.IsValidAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
