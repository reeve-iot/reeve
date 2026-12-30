using System.Text.Json;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Reconciling;

namespace Reeve.Infrastructure.Automations.Matching;

public sealed record ZoneCrossing(Guid GeofenceId, bool Entered);

internal static class GeofenceTriggers
{
    public static IReadOnlyList<AutomationFire> FiresOf(
        AutomationState automations,
        Guid userId,
        IReadOnlyCollection<ZoneCrossing> crossings,
        DateTimeOffset occurredAtUtc)
    {
        if (crossings.Count == 0)
        {
            return [];
        }

        return automations.EnabledTriggers
            .Where(trigger => trigger.CreatedByUserId == userId && Matches(trigger, crossings))
            .Select(trigger => new AutomationFire(
                trigger.AutomationId,
                trigger.Id,
                trigger.TriggerTypeId,
                trigger.ConfigurationJson,
                occurredAtUtc,
                Payload: null,
                FiringDeviceId: null,
                Interval: null))
            .ToList();
    }

    public static Guid? ZoneOf(string triggerTypeId, string configurationJson) =>
        IsGeofence(triggerTypeId) && TryParse(configurationJson) is { } config && IdOf(config, "geofenceId") is { } zone && zone != Guid.Empty
            ? zone
            : null;

    private static bool IsGeofence(string triggerTypeId) =>
        triggerTypeId.Equals(BuiltInTriggerTypes.GeofenceEnter, StringComparison.OrdinalIgnoreCase)
        || triggerTypeId.Equals(BuiltInTriggerTypes.GeofenceLeave, StringComparison.OrdinalIgnoreCase);

    private static bool Matches(EnabledTrigger trigger, IReadOnlyCollection<ZoneCrossing> crossings)
    {
        if (!IsGeofence(trigger.TriggerTypeId))
        {
            return false;
        }

        if (TryParse(trigger.ConfigurationJson) is not { } config
            || (IdOf(config, "userId") is { } reporter && reporter != trigger.CreatedByUserId))
        {
            return false;
        }

        var onEnter = trigger.TriggerTypeId.Equals(BuiltInTriggerTypes.GeofenceEnter, StringComparison.OrdinalIgnoreCase);
        var zone = IdOf(config, "geofenceId") ?? Guid.Empty;
        return crossings.Any(crossing =>
            crossing.Entered == onEnter && (zone == Guid.Empty || crossing.GeofenceId == zone));
    }

    private static Guid? IdOf(Dictionary<string, string> config, string key) =>
        Guid.TryParse(config.GetValueOrDefault(key), out var id) ? id : null;

    private static Dictionary<string, string>? TryParse(string configurationJson)
    {
        try
        {
            return TriggerConfiguration.Parse(configurationJson);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
