using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelChanges;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal static class InputBindingRewrite
{
    public static string? Rewrite(string? inputParametersJson, IReadOnlySet<string> propertyParameters, IDeviceReferenceMap map)
    {
        if (propertyParameters.Count == 0 || string.IsNullOrWhiteSpace(inputParametersJson)) return null;
        JsonObject? root;
        try { root = JsonNode.Parse(inputParametersJson) as JsonObject; }
        catch (JsonException) { return null; }
        if (root is null) return null;

        var changed = false;
        foreach (var (name, node) in root.ToList())
            if (propertyParameters.Contains(name) && node is JsonObject && Move(node, map) is { } moved)
            {
                root[name] = moved;
                changed = true;
            }
        return changed ? root.ToJsonString() : null;
    }

    private static JsonNode? Move(JsonNode binding, IDeviceReferenceMap map)
    {
        try
        {
            using var document = JsonDocument.Parse(binding.ToJsonString());
            if (!PropertyTargets.TryRead(document.RootElement, out var target) || target.Key.Length == 0
                || map.MapDeviceKey(target.DeviceId, target.Key) is not var (newId, newKey))
                return null;
            return JsonNode.Parse(PropertyTargets.ToJson(new PropertyRef(newId, newKey)).GetRawText());
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
