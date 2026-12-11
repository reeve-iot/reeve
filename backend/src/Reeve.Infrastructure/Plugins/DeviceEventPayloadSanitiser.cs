using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

internal sealed class DeviceEventPayloadSanitiser(Guid instanceId, ILogger logger)
{
    internal Reeve.Contracts.DeviceEventOccurredEvent SanitisePayload(
        Reeve.Contracts.DeviceEventOccurredEvent @event,
        string deviceSourceId)
    {
        var payload = @event.Payload;

        var eventId = NormaliseOptional(payload.EventId);
        if (!string.Equals(eventId, payload.EventId, StringComparison.Ordinal))
        {
            payload = payload with { EventId = eventId };
        }

        var plate = NormaliseOptional(payload.Plate);
        if (!string.Equals(plate, payload.Plate, StringComparison.Ordinal))
        {
            payload = payload with { Plate = plate };
        }

        if (plate is { Length: > DeviceEventLog.MaxPlateLength })
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: device event {EventType} from {SourceId} reported a plate of {Length} characters, longer than the {Max} the history column holds; the plate was dropped and the event delivered without it.",
                instanceId, @event.EventType, deviceSourceId, plate.Length, DeviceEventLog.MaxPlateLength);
            payload = payload with { Plate = null };
        }

        var soundClass = NormaliseOptional(payload.SoundClass);
        if (!string.Equals(soundClass, payload.SoundClass, StringComparison.Ordinal))
        {
            payload = payload with { SoundClass = soundClass };
        }

        if (!IsInUnitRange(payload.Confidence))
        {
            WarnOutOfRange(@event.EventType, deviceSourceId, nameof(payload.Confidence), payload.Confidence!.Value,
                "The plugin is likely reporting a percentage where a fraction is expected.");
            payload = payload with { Confidence = null };
        }

        if (!IsInUnitRange(payload.PlateScore))
        {
            WarnOutOfRange(@event.EventType, deviceSourceId, nameof(payload.PlateScore), payload.PlateScore!.Value,
                "The plate itself is kept; only the reader's score is dropped.");
            payload = payload with { PlateScore = null };
        }

        return ReferenceEquals(payload, @event.Payload) ? @event : @event with { Payload = payload };
    }

    private static string? NormaliseOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsInUnitRange(double? value)
        => value is null || (value.Value >= 0.0 && value.Value <= 1.0);

    private void WarnOutOfRange(string eventType, string deviceSourceId, string member, double value, string hint)
        => logger.LogWarning(
            "Plugin instance {InstanceId}: device event {EventType} from {SourceId} reported {Member} {Value}, outside the documented 0..1 range; the value was dropped and the event delivered without it. {Hint}",
            instanceId, eventType, deviceSourceId, member, value, hint);
}
