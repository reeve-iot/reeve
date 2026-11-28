using System.Globalization;
using System.Text.Json;
using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed record TriggerReferenceConfig(Guid? DeviceId, string? CapabilityKey, int? ButtonIndex, string? ToValue = null, string? Operator = null, string? FromValue = null);

internal static class TriggerReferenceConfigReader
{
    public static TriggerReferenceConfig Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(null, null, null);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new(null, null, null);
            Guid? deviceId = null;
            if (root.TryGetProperty("deviceId", out var device) && device.ValueKind == JsonValueKind.String
                && Guid.TryParse(StoredJsonString.Read(device), out var parsed)) deviceId = parsed;
            var key = root.TryGetProperty("canonicalCapabilityKey", out var capability)
                && capability.ValueKind == JsonValueKind.String ? StoredJsonString.Read(capability) : null;
            int? button = null;
            if (root.TryGetProperty("buttonIndex", out var index))
            {
                if (index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var numeric)) button = numeric;
                else if (index.ValueKind == JsonValueKind.String && int.TryParse(StoredJsonString.Read(index), NumberStyles.None,
                    CultureInfo.InvariantCulture, out numeric)) button = numeric;
            }
            return new(deviceId, key, button, ScalarText(root, "toValue"), ScalarText(root, "operator"), ScalarText(root, "fromValue"));
        }
        catch (JsonException)
        {
            return new(null, null, null);
        }
        catch (InvalidOperationException)
        {
            return new(null, null, null);
        }
    }

    private static string? ScalarText(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element) ? element.ValueKind switch
        {
            JsonValueKind.String => StoredJsonString.Read(element),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => element.GetRawText(),
            _ => null,
        } : null;
}
