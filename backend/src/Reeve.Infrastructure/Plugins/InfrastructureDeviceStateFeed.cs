using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed class InfrastructureDeviceStateFeed(ILogger<InfrastructureDeviceStateFeed> logger) : IDeviceStateFeed, IDeviceStateWriteFeed
{
    private readonly ConcurrentDictionary<Func<DeviceStateSnapshot, CancellationToken, Task>, bool> handlers = new();
    private readonly ConcurrentDictionary<Func<DeviceStateSnapshot, DeviceStateWrite?, CancellationToken, Task>, bool> writeHandlers = new();

    public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) =>
        handlers.TryAdd(handler, true);

    public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) =>
        handlers.TryRemove(handler, out _);

    public void Subscribe(Func<DeviceStateSnapshot, DeviceStateWrite?, CancellationToken, Task> handler) =>
        writeHandlers.TryAdd(handler, true);

    public void Unsubscribe(Func<DeviceStateSnapshot, DeviceStateWrite?, CancellationToken, Task> handler) =>
        writeHandlers.TryRemove(handler, out _);

    public Task PublishAsync(DeviceStateSnapshot snapshot, CancellationToken cancellationToken) =>
        PublishAsync(snapshot, null, cancellationToken);

    public async Task PublishAsync(DeviceStateSnapshot snapshot, DeviceStateWrite? write, CancellationToken cancellationToken)
    {
        foreach (var handler in handlers.Keys)
        {
            try
            {
                await handler(snapshot, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Device state feed handler failed for device {DeviceId}.", snapshot.LogicalDeviceId);
            }
        }

        foreach (var handler in writeHandlers.Keys)
        {
            try
            {
                await handler(snapshot, write, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Device state feed handler failed for device {DeviceId}.", snapshot.LogicalDeviceId);
            }
        }
    }
}
