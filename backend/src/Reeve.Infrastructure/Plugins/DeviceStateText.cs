using System.Text.Json;
using CanonicalDevice = Reeve.Contracts.Devices.Canonical.CanonicalDevice;

namespace Reeve.Infrastructure.Plugins;

internal static class DeviceStateText
{
    internal const int MaxDeviceStateJsonDepth = 24;

    private static readonly JsonSerializerOptions _metadataSerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal enum RawStateRead { Read, VendorPayloadDiscarded, Refused }

    internal static RawStateRead ReadRawState(string? stateJson, bool hasCanonicalState, out string? rawForDb, out JsonElement? stateElement)
    {
        rawForDb = null;
        stateElement = null;
        if (string.IsNullOrWhiteSpace(stateJson)) return RawStateRead.Read;
        try
        {
            stateElement = JsonElement.Parse(stateJson, new JsonDocumentOptions { MaxDepth = MaxDeviceStateJsonDepth });
        }
        catch (JsonException)
        {
            return hasCanonicalState ? RawStateRead.VendorPayloadDiscarded : RawStateRead.Refused;
        }
        if (hasCanonicalState && HasUnstorableEscape(stateJson))
        {
            stateElement = null;
            return RawStateRead.VendorPayloadDiscarded;
        }
        rawForDb = stateJson;
        return RawStateRead.Read;
    }

    internal static bool TryPrepareStateText(string? rawJson, CanonicalDevice? canonical, out string? typedStateJson, out string refusal)
    {
        typedStateJson = null;
        refusal = "";
        if (rawJson is not null && HasUnstorableEscape(rawJson))
        {
            refusal = "the raw state holds a NUL or a lone surrogate";
            return false;
        }
        if (canonical is null) return true;
        if (canonical.GetType().Assembly != typeof(CanonicalDevice).Assembly)
        {
            refusal = $"'{canonical.GetType().FullName}' is not a canonical device type of Reeve.Contracts";
            return false;
        }
        try
        {
            typedStateJson = JsonSerializer.Serialize(canonical, canonical.GetType(), _metadataSerializerOptions);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            refusal = ex.Message;
            return false;
        }
        if (!HasUnstorableEscape(typedStateJson))
            return true;
        typedStateJson = null;
        refusal = "the typed state holds a NUL or a lone surrogate";
        return false;
    }

    private static bool HasUnstorableEscape(string json)
    {
        var i = 0;
        while (i < json.Length)
        {
            if (json[i] != '\\') { i++; continue; }
            if (!TryReadUnicodeEscape(json, i, out var code)) { i += 2; continue; }
            if (code == 0 || char.IsLowSurrogate((char)code)) return true;
            if (!char.IsHighSurrogate((char)code)) { i += 6; continue; }
            if (!TryReadUnicodeEscape(json, i + 6, out var low) || !char.IsLowSurrogate((char)low)) return true;
            i += 12;
        }
        return false;
    }

    private static bool TryReadUnicodeEscape(string json, int at, out int code)
    {
        code = 0;
        return at + 6 <= json.Length && json[at] == '\\' && json[at + 1] == 'u'
            && int.TryParse(json.AsSpan(at + 2, 4), System.Globalization.NumberStyles.AllowHexSpecifier, null, out code);
    }
}
