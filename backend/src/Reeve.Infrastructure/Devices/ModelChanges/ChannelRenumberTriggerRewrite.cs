using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal sealed record TriggerRewrite(string ConfigurationJson, string? OldKey, string? NewKey, int? OldButton, int? NewButton);

internal static class ChannelRenumberTriggerRewrite
{
    public static TriggerRewrite? Rewrite(string configurationJson, bool isDeviceEvent, Guid deviceId, IReadOnlyList<ChannelReferenceRewrite> plan)
    {
        var root = ParseOwnedRoot(configurationJson, deviceId);
        if (root is null) return null;

        var (oldKey, newKey) = MapKey(root, plan);
        var (oldButton, newButton) = MapButton(root, isDeviceEvent, plan);
        if (newKey is not null) root["canonicalCapabilityKey"] = newKey;
        return newKey is null && newButton is null ? null : new TriggerRewrite(root.ToJsonString(), oldKey, newKey, oldButton, newButton);
    }

    private static JsonObject? ParseOwnedRoot(string configurationJson, Guid deviceId)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(configurationJson) as JsonObject; }
        catch (JsonException) { return null; }
        if (root is null || root["deviceId"] is not JsonValue device || !device.TryGetValue<string>(out var text)
            || !Guid.TryParse(text, out var configured) || configured != deviceId) return null;
        return root;
    }

    private static (string? OldKey, string? NewKey) MapKey(JsonObject root, IReadOnlyList<ChannelReferenceRewrite> plan)
    {
        string? oldKey = null, newKey = null;
        if (root["canonicalCapabilityKey"] is JsonValue key && key.TryGetValue<string>(out var keyText))
        {
            newKey = plan.FirstOrDefault(item => item.Reference.Kind == DeviceReferenceKind.StateRead
                && string.Equals(item.Reference.CapabilityKey, keyText, StringComparison.Ordinal))?.NewCapabilityKey;
            if (newKey is not null) oldKey = keyText;
        }
        return (oldKey, newKey);
    }

    private static (int? OldButton, int? NewButton) MapButton(JsonObject root, bool isDeviceEvent, IReadOnlyList<ChannelReferenceRewrite> plan)
    {
        int? oldButton = null, newButton = null;
        if (isDeviceEvent && root["buttonIndex"] is JsonValue button)
        {
            var index = ReadButtonIndex(button);
            if (index is { } current
                && plan.FirstOrDefault(item => item.Reference.Kind == DeviceReferenceKind.ButtonEvent && item.OldNumber == current) is { } moved)
            {
                oldButton = current;
                newButton = moved.NewNumber;
                root["buttonIndex"] = button.TryGetValue<string>(out _)
                    ? JsonValue.Create(moved.NewNumber.ToString(CultureInfo.InvariantCulture))
                    : JsonValue.Create(moved.NewNumber);
            }
        }
        return (oldButton, newButton);
    }

    private static int? ReadButtonIndex(JsonValue button) =>
        button.TryGetValue<int>(out var number) ? number
            : button.TryGetValue<string>(out var asText) && int.TryParse(asText, NumberStyles.None, CultureInfo.InvariantCulture, out number)
                ? number : null;
}
