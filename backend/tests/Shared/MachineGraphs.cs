using System.Text.Json;
using ReeveWorkflow.Core.Model;

namespace Reeve.Tests.Shared;

public sealed record GraphStep(string Id, string BlockTypeId)
{
    public IReadOnlyDictionary<string, object?> Config { get; init; } = new Dictionary<string, object?>();

    public IReadOnlyDictionary<string, object?> Literals { get; init; } = new Dictionary<string, object?>();

    public IReadOnlyDictionary<string, string>? TypeArguments { get; init; }
}

public static class MachineGraphs
{
    public static WorkflowDefinition Chain(params GraphStep[] steps)
    {
        var nodes = new List<WorkflowNodeDefinition>
        {
            new() { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
        };
        var edges = new List<WorkflowConnectionDefinition>();
        var previous = "start";
        foreach (var step in steps)
        {
            nodes.Add(new WorkflowNodeDefinition
            {
                Id = step.Id,
                BlockTypeId = step.BlockTypeId,
                Config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(step.Config)),
                TypeArguments = step.TypeArguments?.ToDictionary(pair => pair.Key, pair => pair.Value),
            });
            edges.Add(new WorkflowConnectionDefinition
            {
                Id = $"edge-{step.Id}",
                SourceNodeId = previous,
                TargetNodeId = step.Id,
                Mappings = step.Literals.Count == 0
                    ? null
                    : JsonSerializer.SerializeToElement(step.Literals.ToDictionary(
                        pair => pair.Key, pair => (object)new { type = "literal", literalValue = pair.Value })),
            });
            previous = step.Id;
        }

        return new WorkflowDefinition { Nodes = [.. nodes], Edges = [.. edges] };
    }
}
