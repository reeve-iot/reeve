using System.Text.Json;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Serialization;

namespace Reeve.Infrastructure.Plugins.Wasm;

internal static class WasmCanonicalState
{
    private static readonly string[] TypeNames = Enum.GetNames<DeviceType>()
        .Where(name => name != nameof(DeviceType.Unknown))
        .ToArray();

    public static bool TryRead(string deviceSourceId, string stateJson, out CanonicalDevice? canonical, out string refusal)
    {
        canonical = null;
        refusal = "";
        string? typeName;
        try
        {
            typeName = JsonSerializer.Deserialize<TypeProbe>(stateJson, JsonSerializerOptionsDefaults.CanonicalWire).Type;
        }
        catch (JsonException)
        {
            return true;
        }

        if (typeName is null)
            return true;
        if (string.Equals(typeName, nameof(DeviceType.Unknown), StringComparison.OrdinalIgnoreCase))
        {
            refusal = "state-json names type 'Unknown', which has no canonical record; emit an unknown device's state without a type.";
            return false;
        }
        if (!TypeNames.Contains(typeName, StringComparer.OrdinalIgnoreCase))
            return true;

        CanonicalDeviceState? read;
        using (var document = ParseOrNull(stateJson))
            read = CanonicalDeviceStateReader.ReadTypedState(document);
        if (read is null)
        {
            refusal = $"state-json names canonical type '{typeName}' but is not a valid canonical {typeName} record.";
            return false;
        }

        var device = read.Device;
        canonical = device with
        {
            SourceId = deviceSourceId,
            FriendlyName = string.IsNullOrWhiteSpace(device.FriendlyName) ? deviceSourceId : device.FriendlyName,
            Online = true,
        };
        return true;
    }

    private static JsonDocument? ParseOrNull(string json)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
    }

    private readonly record struct TypeProbe(string? Type);
}
