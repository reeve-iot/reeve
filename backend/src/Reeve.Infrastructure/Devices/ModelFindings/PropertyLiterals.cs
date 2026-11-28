using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Reeve.Application.Automations;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed record PropertyLiteral(WorkflowNodeRef Node, string Input, PropertyRef Target);

internal static class PropertyLiterals
{
    public static IReadOnlyList<PropertyLiteral> Read(string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson)) return [];
        WorkflowDefinition? definition;
        try { definition = JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions); }
        catch (JsonException) { return []; }
        return definition is null ? [] : Read(definition);
    }

    public static IReadOnlyList<PropertyLiteral> Read(WorkflowDefinition definition)
    {
        var result = new List<PropertyLiteral>();
        Visit(definition, CanvasPath.Root, result);
        return result;
    }

    public static bool TryReadLiteral(WorkflowNodeDefinition node, WorkflowDefinition canvas, string input, out JsonElement literal)
    {
        literal = default;
        return CountMappings(node, canvas, input) == 1 && FindLiteral(node, canvas, input, out _, out literal);
    }

    public static bool TryReadTarget(WorkflowNodeDefinition node, WorkflowDefinition canvas, string input, [NotNullWhen(true)] out PropertyRef? target)
    {
        target = null;
        return TryReadLiteral(node, canvas, input, out var literal) && TryRead(literal, out target);
    }

    public static IReadOnlyDictionary<string, PropertyRef> TargetsOf(WorkflowNodeDefinition node, WorkflowDefinition canvas)
    {
        var targets = new Dictionary<string, PropertyRef>(StringComparer.Ordinal);
        foreach (var input in WorkflowInputTracer.IncomingMappings(node, canvas).Where(mapping => mapping.IsLiteral).Select(mapping => mapping.TargetInput).Distinct())
            if (TryReadTarget(node, canvas, input, out var target))
                targets[input] = target;
        return targets;
    }

    public static bool TryFindLiteralEdge(WorkflowNodeDefinition node, WorkflowDefinition canvas, string input,
        [NotNullWhen(true)] out WorkflowConnectionDefinition? edge) =>
        FindLiteral(node, canvas, input, out edge, out _) && CountMappings(node, canvas, input) == 1;

    private static void Visit(WorkflowDefinition canvas, CanvasPath at, List<PropertyLiteral> result)
    {
        foreach (var node in canvas.Nodes ?? [])
        {
            if (node is null) continue;
            foreach (var (input, target) in TargetsOf(node, canvas))
                result.Add(new PropertyLiteral(new WorkflowNodeRef(at, node.Id), input, target));
            foreach (var (branch, sub) in node.SubCanvases ?? [])
                if (sub is not null) Visit(sub, at.Child(node.Id, branch), result);
        }
    }

    private static int CountMappings(WorkflowNodeDefinition node, WorkflowDefinition canvas, string input) =>
        WorkflowInputTracer.IncomingMappings(node, canvas).Count(mapping => string.Equals(mapping.TargetInput, input, StringComparison.Ordinal));

    private static bool FindLiteral(WorkflowNodeDefinition node, WorkflowDefinition canvas, string input,
        [NotNullWhen(true)] out WorkflowConnectionDefinition? edge, out JsonElement literal)
    {
        foreach (var candidate in canvas.Edges ?? [])
        {
            if (candidate is not { Mappings: { ValueKind: JsonValueKind.Object } mappings }
                || !string.Equals(candidate.TargetNodeId, node.Id, StringComparison.Ordinal))
                continue;
            foreach (var property in mappings.EnumerateObject())
            {
                if (!string.Equals(property.Name, input, StringComparison.Ordinal) || property.Value.ValueKind != JsonValueKind.Object
                    || !WorkflowGraphHelpers.TryGetPropertyIgnoreCase(property.Value, "type", out var type) || type.ValueKind != JsonValueKind.String
                    || !string.Equals(type.GetString(), "literal", StringComparison.OrdinalIgnoreCase)
                    || !WorkflowGraphHelpers.TryGetPropertyIgnoreCase(property.Value, "literalValue", out literal))
                    continue;
                edge = candidate;
                return true;
            }
        }

        edge = null;
        literal = default;
        return false;
    }

    private static bool TryRead(JsonElement literal, [NotNullWhen(true)] out PropertyRef? target)
    {
        try { return PropertyTargets.TryRead(literal, out target); }
        catch (InvalidOperationException)
        {
            target = null;
            return false;
        }
    }
}
