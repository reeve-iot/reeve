using System.Text.Json;

namespace Reeve.Domain.Alerts;

public static class RollAlertMetadata
{
    public static bool TryReadIntentId(string? metadataJson, out Guid intentId)
    {
        intentId = Guid.Empty;
        if (metadataJson is null) return false;
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("intentId", out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out intentId)
                && intentId != Guid.Empty;
        }
        catch (JsonException)
        {
            intentId = Guid.Empty;
            return false;
        }
    }

    public static bool Matches(string? metadataJson, Guid expectedIntentId) =>
        expectedIntentId != Guid.Empty
        && TryReadIntentId(metadataJson, out var storedIntentId)
        && storedIntentId == expectedIntentId;
}
