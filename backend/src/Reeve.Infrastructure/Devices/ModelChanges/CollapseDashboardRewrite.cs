using System.Text.Json.Nodes;
using Reeve.Application.Devices.ModelChanges;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal static class CollapseDashboardRewrite
{
    public static string? Rewrite(string definitionJson, Guid oldDeviceId, CollapsePlan plan)
    {
        if (!plan.Carries(oldDeviceId)) return null;
        JsonNode? root;
        try { root = JsonNode.Parse(definitionJson); }
        catch (System.Text.Json.JsonException) { return null; }
        return root is not null && Walk(root, oldDeviceId, plan) ? root.ToJsonString() : null;
    }

    private static bool Walk(JsonNode node, Guid oldDeviceId, CollapsePlan plan)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject obj:
                if (IsDeviceWidgetOf(obj, oldDeviceId))
                {
                    RewriteDeviceWidget(obj, oldDeviceId, plan);
                    changed = true;
                }
                foreach (var child in obj.Select(pair => pair.Value).OfType<JsonNode>().ToList())
                    changed |= Walk(child, oldDeviceId, plan);
                break;
            case JsonArray array:
                foreach (var child in array.OfType<JsonNode>().ToList())
                    changed |= Walk(child, oldDeviceId, plan);
                break;
        }
        return changed;
    }

    private static void RewriteDeviceWidget(JsonObject obj, Guid oldDeviceId, CollapsePlan plan)
    {
        obj["deviceId"] = plan.NewDeviceId.ToString("D");
        if (obj["hiddenCapabilities"] is JsonArray hidden)
        {
            var mapped = hidden.Select(item => item is JsonValue value && value.TryGetValue<string>(out var key) ? plan.MapKey(oldDeviceId, key) : null)
                .OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            obj["hiddenCapabilities"] = new JsonArray(mapped.Select(key => (JsonNode?)JsonValue.Create(key)).ToArray());
        }
    }

    private static bool IsDeviceWidgetOf(JsonObject obj, Guid oldDeviceId) =>
        obj["type"] is JsonValue type && type.TryGetValue<string>(out var typeText) && typeText == "device"
        && obj["deviceId"] is JsonValue device && device.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) && id == oldDeviceId;
}
