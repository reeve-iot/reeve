using System.Text.Json;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Blueprints;

internal static class BlueprintGatedNodes
{
    public sealed record GatedNode(string NodeId, string BlockTypeId);

    public static bool TryFind(string? definitionJson, WorkflowBlockRegistry blocks, out IReadOnlyList<GatedNode> gatedNodes)
    {
        var found = new List<GatedNode>();
        gatedNodes = found;
        if (string.IsNullOrWhiteSpace(definitionJson))
            return true;

        try
        {
            using var doc = JsonDocument.Parse(definitionJson);
            Collect(doc.RootElement, blocks, found);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException && !DatabaseContention.IsDatabaseFault(ex))
        {
            gatedNodes = [];
            return false;
        }
    }

    public static IEnumerable<JsonElement> EveryCasing(JsonElement element, string name) =>
        element.EnumerateObject()
            .Where(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            .Select(property => property.Value);

    private static bool IsGatedBlock(string? blockTypeId, WorkflowBlockRegistry blocks) =>
        !string.IsNullOrWhiteSpace(blockTypeId)
        && (WorkflowScriptingSwitch.IsScriptBlockId(blockTypeId) || blocks.Find(blockTypeId)?.IsPrivileged == true);

    private static void Collect(JsonElement canvas, WorkflowBlockRegistry blocks, List<GatedNode> found)
    {
        if (canvas.ValueKind != JsonValueKind.Object)
            return;

        foreach (var nodes in EveryCasing(canvas, "nodes").Where(n => n.ValueKind == JsonValueKind.Array))
        {
            foreach (var node in nodes.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Object))
            {
                var gatedType = EveryCasing(node, "blockTypeId").Concat(EveryCasing(node, "type"))
                    .Where(t => t.ValueKind == JsonValueKind.String)
                    .Select(t => t.GetString())
                    .FirstOrDefault(t => IsGatedBlock(t, blocks));
                if (gatedType is not null)
                {
                    found.Add(new GatedNode(
                        EveryCasing(node, "id")
                            .Where(i => i.ValueKind == JsonValueKind.String)
                            .Select(i => i.GetString())
                            .FirstOrDefault() ?? "unknown",
                        gatedType));
                }

                foreach (var subCanvases in EveryCasing(node, "subCanvases").Where(c => c.ValueKind == JsonValueKind.Object))
                {
                    foreach (var subCanvas in subCanvases.EnumerateObject())
                        Collect(subCanvas.Value, blocks, found);
                }
            }
        }
    }
}
