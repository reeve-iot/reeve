using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed class DeviceEventEdgePublisher(
    InfrastructureDeviceEventFeed deviceEventFeed,
    IServiceScopeFactory scopeFactory,
    ILogger logger,
    string logSource)
{
    public async Task PublishAsync(
        Guid logicalDeviceId,
        DeviceEventOccurredEvent @event,
        string? rawPayload,
        DateTimeOffset? observedAtUtc,
        CancellationToken cancellationToken,
        Action? reachedFeed = null)
    {
        using var scope = scopeFactory.CreateScope();
        await PublishAsync(scope, logicalDeviceId, @event, rawPayload, observedAtUtc, cancellationToken, reachedFeed).ConfigureAwait(false);
    }

    public async Task PublishAsync(
        IServiceScope scope,
        Guid logicalDeviceId,
        DeviceEventOccurredEvent @event,
        string? rawPayload,
        DateTimeOffset? observedAtUtc,
        CancellationToken cancellationToken,
        Action? reachedFeed = null)
    {
        var snapshot = new DeviceEventSnapshot(
            logicalDeviceId, @event.EventType, @event.Payload, @event.OccurredAtUtc,
            RawPayload: rawPayload, ObservedAtUtc: observedAtUtc);
        await deviceEventFeed.PublishAsync(snapshot, cancellationToken).ConfigureAwait(false);
        reachedFeed?.Invoke();

        var realtimeNotifier = scope.ServiceProvider.GetRequiredService<IDeviceRealtimeNotifier>();
        try
        {
            await realtimeNotifier.NotifyDeviceEventOccurredAsync(@event with { DeviceId = logicalDeviceId }, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            await PersistEventLogAsync(scope, logicalDeviceId, @event, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PersistEventLogAsync(
        IServiceScope scope,
        Guid logicalDeviceId,
        DeviceEventOccurredEvent @event,
        CancellationToken cancellationToken)
    {
        try
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceEventLogs.Add(new DeviceEventLog(
                Guid.NewGuid(),
                logicalDeviceId,
                @event.OccurredAtUtc,
                @event.EventType,
                @event.Payload.ButtonIndex,
                @event.Payload.ClickCount,
                @event.Payload.SceneId,
                @event.Payload.Raw,
                @event.Payload.ObjectClass,
                @event.Payload.Zone,
                @event.Payload.Confidence,
                @event.Payload.ChimeSound,
                @event.Payload.EventId,
                @event.Payload.Plate,
                @event.Payload.PlateScore,
                @event.Payload.SoundClass));
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "{Source}: failed to persist device-event history row for device {DeviceId} ({EventType}); event delivery was unaffected.",
                logSource, logicalDeviceId, @event.EventType);
        }
    }
}
