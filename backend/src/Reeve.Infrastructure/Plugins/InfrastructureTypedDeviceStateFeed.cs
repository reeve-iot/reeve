using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed class InfrastructureTypedDeviceStateFeed(ILogger<InfrastructureTypedDeviceStateFeed> logger) : ITypedDeviceStateFeed
{
    public delegate Task CanonicalStateHandler(
        TypedDeviceSnapshot snapshot,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
        CanonicalStateStamp stamp,
        CancellationToken cancellationToken);

    public readonly record struct CanonicalStateStamp(Guid SourceId, long Version, IReadOnlyList<WaitingRun> WaitingRuns);

    private readonly ConcurrentDictionary<Func<TypedDeviceSnapshot, CancellationToken, Task>, bool> handlers = new();
    private readonly ConcurrentDictionary<CanonicalStateHandler, bool> canonicalHandlers = new();

    public void Subscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler) =>
        handlers.TryAdd(handler, true);

    public void Unsubscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler) =>
        handlers.TryRemove(handler, out _);

    public void SubscribeCanonical(CanonicalStateHandler handler) =>
        canonicalHandlers.TryAdd(handler, true);

    public void UnsubscribeCanonical(CanonicalStateHandler handler) =>
        canonicalHandlers.TryRemove(handler, out _);

    public async Task PublishAsync(
        TypedDeviceSnapshot snapshot,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
        CanonicalStateStamp stamp,
        CancellationToken cancellationToken)
    {
        await PublishAsync(snapshot, cancellationToken);
        foreach (var handler in canonicalHandlers.Keys)
        {
            try
            {
                await handler(snapshot, canonicalState, stamp, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Typed device state feed canonical handler failed for device {DeviceId}.", snapshot.LogicalDeviceId);
            }
        }
    }

    public async Task PublishAsync(TypedDeviceSnapshot snapshot, CancellationToken cancellationToken)
    {
        foreach (var handler in handlers.Keys)
        {
            try
            {
                await handler(snapshot, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Typed device state feed handler failed for device {DeviceId}.", snapshot.LogicalDeviceId);
            }
        }
    }
}
