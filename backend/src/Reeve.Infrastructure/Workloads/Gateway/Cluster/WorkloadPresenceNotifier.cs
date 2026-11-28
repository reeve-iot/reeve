using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed class WorkloadPresenceNotifier : IWorkloadPresenceNotifier, IDisposable
{
    private readonly IWorkloadClusterBus _bus;
    private readonly ILogger<WorkloadPresenceNotifier> _logger;

    private readonly ConcurrentDictionary<Guid, Func<WorkloadPresenceEvent, CancellationToken, Task>> _observers = new();
    private readonly object _busGate = new();
    private IDisposable? _busSubscription;

    public WorkloadPresenceNotifier(
        IWorkloadClusterBus bus,
        ILogger<WorkloadPresenceNotifier> logger)
    {
        _bus = bus;
        _logger = logger;
    }

    public async ValueTask EmitAsync(WorkloadPresenceEvent presenceEvent, CancellationToken cancellationToken = default)
    {
        await DispatchLocalAsync(presenceEvent, cancellationToken).ConfigureAwait(false);

        await _bus.PublishAsync(ClusterChannels.GatewayPresenceEvents, presenceEvent, cancellationToken).ConfigureAwait(false);
    }

    public IDisposable Subscribe(Func<WorkloadPresenceEvent, CancellationToken, Task> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);

        EnsureBusSubscribed();

        var token = Guid.NewGuid();
        _observers[token] = observer;
        return new Registration(this, token);
    }

    private void EnsureBusSubscribed()
    {
        if (_busSubscription is not null)
        {
            return;
        }

        lock (_busGate)
        {
            _busSubscription ??= _bus.Subscribe<WorkloadPresenceEvent>(
                ClusterChannels.GatewayPresenceEvents,
                (evt, ct) => DispatchLocalAsync(evt, ct));
        }
    }

    private async Task DispatchLocalAsync(WorkloadPresenceEvent presenceEvent, CancellationToken cancellationToken)
    {
        foreach (var observer in _observers.Values)
        {
            try
            {
                await observer(presenceEvent, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Workload presence observer threw for {Kind} of instance {InstanceId}; continuing.",
                    presenceEvent.Kind, presenceEvent.InstanceId);
            }
        }
    }

    public void Dispose()
    {
        _busSubscription?.Dispose();
        _busSubscription = null;
        _observers.Clear();
    }

    private sealed class Registration(WorkloadPresenceNotifier owner, Guid token) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            owner._observers.TryRemove(token, out _);
        }
    }
}
