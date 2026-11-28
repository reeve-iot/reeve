using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed class InfrastructureUserLocationFeed : IUserLocationFeed, IDisposable
{
    private readonly ILogger<InfrastructureUserLocationFeed> _logger;
    private readonly IClusterBus _clusterBus;
    private readonly IDisposable? _subscription;
    private readonly ConcurrentDictionary<Func<UserLocationSnapshot, CancellationToken, Task>, bool> _handlers = new();

    public InfrastructureUserLocationFeed(
        IClusterBus clusterBus,
        ILogger<InfrastructureUserLocationFeed> logger)
    {
        _logger = logger;
        _clusterBus = clusterBus;
        _subscription = clusterBus.Subscribe<UserLocationSnapshot>(
            ClusterChannels.UserLocationUpdates,
            (snapshot, _) => DispatchToHandlersAsync(snapshot));
    }

    public void Subscribe(Func<UserLocationSnapshot, CancellationToken, Task> handler) =>
        _handlers.TryAdd(handler, true);

    public void Unsubscribe(Func<UserLocationSnapshot, CancellationToken, Task> handler) =>
        _handlers.TryRemove(handler, out _);

    public async Task PublishAsync(UserLocationSnapshot snapshot, CancellationToken cancellationToken)
    {
        await DispatchToHandlersAsync(snapshot).ConfigureAwait(false);
        await _clusterBus.PublishAsync(ClusterChannels.UserLocationUpdates, snapshot, cancellationToken)
            .ConfigureAwait(false);
    }

    private Task DispatchToHandlersAsync(UserLocationSnapshot snapshot)
    {
        foreach (var handler in _handlers.Keys)
        {
            Task.Run(async () =>
            {
                try
                {
                    await handler(snapshot, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "User location feed handler failed for user {UserId}.", snapshot.UserId);
                }
            });
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _subscription?.Dispose();
    }
}
