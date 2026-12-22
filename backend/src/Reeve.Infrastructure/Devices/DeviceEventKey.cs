using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Devices;

public static class DeviceEventKey
{
    private const string PayloadNamed = "payload:";

    public static string OfPress(DeviceEventSnapshot snapshot)
        => snapshot.ObservedAtUtc is null ? PayloadNamed + Of(snapshot) : Of(snapshot);

    public static bool IsPayloadNamed(string? key)
        => key is not null && key.StartsWith(PayloadNamed, StringComparison.Ordinal);

    public static string Of(DeviceEventSnapshot snapshot)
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

    private static string Sha256Hex(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}
