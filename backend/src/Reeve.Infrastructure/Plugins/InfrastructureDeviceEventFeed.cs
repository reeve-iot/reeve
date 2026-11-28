using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed class InfrastructureDeviceEventFeed(ILogger<InfrastructureDeviceEventFeed> logger) : IDeviceEventFeed
{
    private readonly ConcurrentDictionary<Func<DeviceEventSnapshot, CancellationToken, Task>, bool> _handlers = new();

    public void Subscribe(Func<DeviceEventSnapshot, CancellationToken, Task> handler) =>
        _handlers.TryAdd(handler, true);

    public void Unsubscribe(Func<DeviceEventSnapshot, CancellationToken, Task> handler) =>
        _handlers.TryRemove(handler, out _);

    public async Task PublishAsync(DeviceEventSnapshot snapshot, CancellationToken cancellationToken)
    {
        foreach (var handler in _handlers.Keys)
        {
            try
            {
                await handler(snapshot, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Device event feed handler failed for device {DeviceId} event {EventType}.",
                    snapshot.LogicalDeviceId, snapshot.EventType);
            }
        }
    }
}
