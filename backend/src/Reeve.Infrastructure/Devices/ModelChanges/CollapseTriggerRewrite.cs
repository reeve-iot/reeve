using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Application.Devices.ModelChanges;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal static class CollapseTriggerRewrite
{
    public static string? Rewrite(string configurationJson, bool isDeviceEvent, Guid oldDeviceId, CollapsePlan plan)
    {
        var root = ParseOwnedRoot(configurationJson, oldDeviceId);
        if (root is null) return null;
        if (!TryMapKey(root, oldDeviceId, plan, out var newKey)) return null;
        if (!TryMapButton(root, isDeviceEvent, oldDeviceId, plan, out var newButton)) return null;
        if (isDeviceEvent && newKey is null && newButton is null && root["buttonIndex"] is null
            && plan.MapWholeDeviceButton(oldDeviceId) is { } whole)
            newButton = JsonValue.Create(whole);
        if (newKey is null && newButton is null) return null;

        root["deviceId"] = plan.NewDeviceId.ToString("D");
        if (newKey is not null) root["canonicalCapabilityKey"] = newKey;
        if (newButton is not null) root["buttonIndex"] = newButton;
        return root.ToJsonString();
    }

    private static JsonObject? ParseOwnedRoot(string configurationJson, Guid oldDeviceId)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(configurationJson) as JsonObject; }
        catch (JsonException) { return null; }
        if (root is null || root["deviceId"] is not JsonValue device || !device.TryGetValue<string>(out var text)
            || !Guid.TryParse(text, out var deviceId) || deviceId != oldDeviceId) return null;
        return root;
    }

    private static bool TryMapKey(JsonObject root, Guid oldDeviceId, CollapsePlan plan, out string? newKey)
    {
        newKey = null;
        if (root["canonicalCapabilityKey"] is JsonValue key && key.TryGetValue<string>(out var keyText) && keyText.Length > 0)
        {
            newKey = plan.MapKey(oldDeviceId, keyText);
            if (newKey is null) return false;
        }
        return true;
    }

    private static bool TryMapButton(JsonObject root, bool isDeviceEvent, Guid oldDeviceId, CollapsePlan plan, out JsonNode? newButton)
    {
        newButton = null;
        if (isDeviceEvent && root["buttonIndex"] is JsonValue button)
        {
            var index = ReadButtonIndex(button);
            if (index is null) return false;
            if (plan.MapButton(oldDeviceId, index.Value) is not { } mapped) return false;
            newButton = button.TryGetValue<string>(out _)
                ? JsonValue.Create(mapped.ToString(CultureInfo.InvariantCulture))
                : JsonValue.Create(mapped);
        }
        return true;
    }

    private static int? ReadButtonIndex(JsonValue button) =>
        button.TryGetValue<int>(out var number) ? number
            : button.TryGetValue<string>(out var asText) && int.TryParse(asText, NumberStyles.None, CultureInfo.InvariantCulture, out number)
                ? number : null;
}
