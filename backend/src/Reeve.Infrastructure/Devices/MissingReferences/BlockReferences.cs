using System.Text.Json;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Devices.ModelFindings;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Devices.MissingReferences;

internal static class BlockReferences
{
    private static readonly Dictionary<string, (string Field, MissingReferenceKind Kind)> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SetHelperValue"] = (SetHelperValueBlockFactory.HelperIdField, MissingReferenceKind.Helper),
        ["IncrementHelper"] = (SetHelperValueBlockFactory.HelperIdField, MissingReferenceKind.Helper),
        ["ActivateScene"] = (ActivateSceneBlockFactory.SceneField, MissingReferenceKind.Scene),
        [WorkflowGraphHelpers.SubWorkflowBlockTypeId] = (SubWorkflowReferences.WorkflowIdKey, MissingReferenceKind.Workflow),
    };

    public static IReadOnlyList<(string Reference, MissingReferenceKind Kind, Guid TargetId)> Read(string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson)) return [];
        WorkflowDefinition? definition;
        try { definition = JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions); }
        catch (JsonException) { return []; }
        var result = new List<(string, MissingReferenceKind, Guid)>();
        if (definition is not null) Visit(definition, CanvasPath.Root, result);
        return result;
    }

    private static void Visit(WorkflowDefinition canvas, CanvasPath at, List<(string, MissingReferenceKind, Guid)> result)
    {
        foreach (var node in canvas.Nodes ?? [])
        {
            if (node is null) continue;
            if (node.BlockTypeId is { } type && Named.TryGetValue(type, out var named)
                && TryReadStored(node, canvas, named.Field, out var element) && element.ValueKind == JsonValueKind.String
                && Guid.TryParse(StoredJsonString.Read(element), out var targetId) && targetId != Guid.Empty)
                result.Add((WorkflowNodeReferences.For(new WorkflowNodeRef(at, node.Id), named.Field), named.Kind, targetId));
            foreach (var (branch, sub) in node.SubCanvases ?? [])
                if (sub is not null) Visit(sub, at.Child(node.Id, branch), result);
        }
    }

    private static bool TryReadStored(WorkflowNodeDefinition node, WorkflowDefinition canvas, string field, out JsonElement stored)
    {
        if (WorkflowInputTracer.IncomingMappings(node, canvas).Any(mapping => mapping.TargetInput == field))
            return PropertyLiterals.TryReadLiteral(node, canvas, field, out stored);
        stored = default;
        return node.Config is { } config && config.TryGetValue(field, out stored);
    }
}
