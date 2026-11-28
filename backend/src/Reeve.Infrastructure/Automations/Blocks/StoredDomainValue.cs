using System.Globalization;
using System.Text.Json;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Automations.Blocks;

internal static class StoredDomainValue
{
    private static readonly IReadOnlyList<string> KindNames = Enum.GetNames<CapabilityKind>();

    internal static DeviceCommandValue? TryRead(string key, JsonElement kind, JsonElement value)
    {
        if (StoredJsonString.Read(kind) is not { } name || !KindNames.Contains(name, StringComparer.Ordinal)
            || !PropertyTargets.TryResolveKey(key, out var entry) || entry.Kind != Enum.Parse<CapabilityKind>(name))
            return null;
        return LiteralOf(entry.Kind, value) is { } literal ? SetPropertyBlock.TryReadDomainValue(key, literal) : null;
    }

    private static JsonElement? LiteralOf(CapabilityKind kind, JsonElement value) => (kind, value.ValueKind) switch
    {
        (CapabilityKind.Number, JsonValueKind.String) when double.TryParse(StoredJsonString.Read(value), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) => JsonSerializer.SerializeToElement(number),
        (CapabilityKind.Enum, JsonValueKind.True or JsonValueKind.False) => JsonSerializer.SerializeToElement(value.ValueKind == JsonValueKind.True ? "true" : "false"),
        (CapabilityKind.Enum, JsonValueKind.Number) => JsonSerializer.SerializeToElement(value.TryGetInt64(out var whole)
            ? whole.ToString(CultureInfo.InvariantCulture) : value.GetDouble().ToString(CultureInfo.InvariantCulture)),
        (CapabilityKind.Enum, JsonValueKind.String) when StoredJsonString.Read(value) is not null => value,
        (CapabilityKind.TokenSet, JsonValueKind.String) => TokenSetText(StoredJsonString.Read(value)),
        (_, JsonValueKind.Number or JsonValueKind.Array) => value,
        _ => null,
    };

    private static JsonElement? TokenSetText(string? text)
    {
        if (text?.Trim() is not { } raw || !raw.StartsWith('['))
            return null;
        try
        {
            using var document = JsonDocument.Parse(raw);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
