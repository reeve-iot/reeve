using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public static class FireDedupKey
{
    public const string PayloadNamed = "payload:";

    public static string ForState(DeviceStateSnapshot snapshot)
    {
        var source = string.IsNullOrEmpty(snapshot.SourceId)
            ? snapshot.LogicalDeviceId.ToString("N")
            : snapshot.SourceId;

        if (snapshot.SourceTimestampUtc is { } observed)
            return $"state:{source}|obs:{observed.UtcDateTime:O}";

        if (!string.IsNullOrEmpty(snapshot.StateJson))
            return $"{PayloadNamed}state:{source}|sha:{Sha256Hex(snapshot.StateJson)}";

        if (snapshot.CanonicalState is { Count: > 0 } values)
            return $"{PayloadNamed}state:{source}|canon:{CanonicalValuesHash(values)}";

        throw new InvalidOperationException(
            $"State snapshot of device {snapshot.LogicalDeviceId:N} from source '{source}' carries no observed-at, raw payload or canonical values, so it has no cluster-stable fire key.");
    }

    public static string ForEventFire(DeviceEventSnapshot snapshot)
        => snapshot.ObservedAtUtc is null ? PayloadNamed + ForEvent(snapshot) : ForEvent(snapshot);

    public static bool IsPayloadNamed(string? key)
        => key is not null && key.StartsWith(PayloadNamed, StringComparison.Ordinal);

    public static string ForEvent(DeviceEventSnapshot snapshot)
    {
        var button = snapshot.Payload.ButtonIndex?.ToString(CultureInfo.InvariantCulture) ?? "-";
        var clicks = snapshot.Payload.ClickCount?.ToString(CultureInfo.InvariantCulture) ?? "-";
        var scene = snapshot.Payload.SceneId ?? "-";
        var raw = snapshot.Payload.Raw ?? string.Empty;

        var eventId = string.IsNullOrWhiteSpace(snapshot.EventId) ? string.Empty : snapshot.EventId.Trim();
        var observedAt = snapshot.ObservedAtUtc is { } observed
            ? observed.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
            : string.Empty;
        var identity = $"{eventId}|{snapshot.RawPayload ?? string.Empty}|{observedAt}";

        var stable = $"{snapshot.LogicalDeviceId:N}|{snapshot.EventType}|{button}|{clicks}|{scene}|{raw}|{identity}";
        return $"event:{snapshot.LogicalDeviceId:N}|{snapshot.EventType}|sha:{Sha256Hex(stable)}";
    }

    public static string ForLocation(UserLocationSnapshot snapshot, GeofenceEventType expectedEventType)
    {
        var lat = snapshot.Latitude.ToString("R", CultureInfo.InvariantCulture);
        var lon = snapshot.Longitude.ToString("R", CultureInfo.InvariantCulture);
        var stable = $"{snapshot.UserId:N}|{expectedEventType}|{snapshot.RecordedAtUtc.UtcDateTime:O}|{lat}|{lon}";
        return $"geo:sha:{Sha256Hex(stable)}";
    }

    public static string? ScopedToTrigger(Guid triggerId, string? eventKey)
    {
        if (string.IsNullOrEmpty(eventKey)) return eventKey;
        return IsPayloadNamed(eventKey)
            ? $"{PayloadNamed}trigger:{triggerId:N}|{eventKey[PayloadNamed.Length..]}"
            : $"trigger:{triggerId:N}|{eventKey}";
    }

    private static string CanonicalValuesHash(IReadOnlyDictionary<string, string?> values)
    {
        var builder = new StringBuilder();
        foreach (var (key, value) in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            builder.Append(key.Length).Append(':').Append(key)
                .Append('=').Append(value is null ? "-" : $"{value.Length}:{value}").Append(';');
        }

        return Sha256Hex(builder.ToString());
    }

    private static string Sha256Hex(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}
