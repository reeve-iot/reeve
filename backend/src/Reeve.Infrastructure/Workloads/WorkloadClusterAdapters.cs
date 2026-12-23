using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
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
