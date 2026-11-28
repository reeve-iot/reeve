using System.Text.Json;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Devices.ModelFindings;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Devices.MissingReferences;

internal static class HelperBlockReferences
{
    private static readonly HashSet<string> HelperBlocks = new(StringComparer.OrdinalIgnoreCase) { "SetHelperValue", "IncrementHelper" };

    public static IReadOnlyList<(string Reference, Guid HelperId)> Read(string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson)) return [];
        WorkflowDefinition? definition;
        try { definition = JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions); }
        catch (JsonException) { return []; }
        var result = new List<(string, Guid)>();
        if (definition is not null) Visit(definition, CanvasPath.Root, result);
        return result;
    }

    private static void Visit(WorkflowDefinition canvas, CanvasPath at, List<(string, Guid)> result)
    {
        foreach (var node in canvas.Nodes ?? [])
        {
            if (node is null) continue;
            if (HelperBlocks.Contains(node.BlockTypeId)
                && node.Config is { } config
                && !WorkflowInputTracer.IncomingMappings(node, canvas).Any(mapping => mapping.TargetInput == SetHelperValueBlockFactory.HelperIdField)
                && config.TryGetValue(SetHelperValueBlockFactory.HelperIdField, out var element) && element.ValueKind == JsonValueKind.String
                && Guid.TryParse(StoredJsonString.Read(element), out var helperId) && helperId != Guid.Empty)
                result.Add((WorkflowNodeReferences.For(new WorkflowNodeRef(at, node.Id), SetHelperValueBlockFactory.HelperIdField), helperId));
            foreach (var (branch, sub) in node.SubCanvases ?? [])
                if (sub is not null) Visit(sub, at.Child(node.Id, branch), result);
        }
    }
}
