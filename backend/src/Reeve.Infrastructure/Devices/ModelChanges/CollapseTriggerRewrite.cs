using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Application.Devices.ModelChanges;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal static class CollapseTriggerRewrite
{
    public static string? Rewrite(string configurationJson, bool isDeviceEvent, Guid oldDeviceId, CollapsePlan plan)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(configurationJson) as JsonObject; }
        catch (JsonException) { return null; }
        if (root is null || root["deviceId"] is not JsonValue device || !device.TryGetValue<string>(out var text)
            || !Guid.TryParse(text, out var deviceId) || deviceId != oldDeviceId) return null;

        string? newKey = null;
        if (root["canonicalCapabilityKey"] is JsonValue key && key.TryGetValue<string>(out var keyText) && keyText.Length > 0)
        {
            newKey = plan.MapKey(oldDeviceId, keyText);
            if (newKey is null) return null;
        }
        JsonNode? newButton = null;
        if (isDeviceEvent && root["buttonIndex"] is JsonValue button)
        {
            int? index = button.TryGetValue<int>(out var number) ? number
                : button.TryGetValue<string>(out var asText) && int.TryParse(asText, NumberStyles.None, CultureInfo.InvariantCulture, out number)
                    ? number : null;
            if (index is null) return null;
            if (plan.MapButton(oldDeviceId, index.Value) is not { } mapped) return null;
            newButton = button.TryGetValue<string>(out _)
                ? JsonValue.Create(mapped.ToString(CultureInfo.InvariantCulture))
                : JsonValue.Create(mapped);
        }
        if (isDeviceEvent && newKey is null && newButton is null && root["buttonIndex"] is null
            && plan.MapWholeDeviceButton(oldDeviceId) is { } whole)
            newButton = JsonValue.Create(whole);
        if (newKey is null && newButton is null) return null;

        root["deviceId"] = plan.NewDeviceId.ToString("D");
        if (newKey is not null) root["canonicalCapabilityKey"] = newKey;
        if (newButton is not null) root["buttonIndex"] = newButton;
        return root.ToJsonString();
    }
}
