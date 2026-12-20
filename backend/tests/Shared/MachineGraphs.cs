using System.Text.Json;
using ReeveWorkflow.Core.Model;

namespace Reeve.Tests.Shared;

public sealed record GraphStep(string Id, string BlockTypeId)
{
    public IReadOnlyDictionary<string, object?> Config { get; init; } = new Dictionary<string, object?>();

    public IReadOnlyDictionary<string, object?> Literals { get; init; } = new Dictionary<string, object?>();

    public IReadOnlyDictionary<string, string>? TypeArguments { get; init; }

    public NodeErrorConfig? ErrorPolicy { get; init; }

    public IReadOnlyDictionary<string, WorkflowDefinition>? Bodies { get; init; }

    public IReadOnlyDictionary<string, (string Source, string Output)>? Wires { get; init; }
}

public static class MachineGraphs
{
    public static WorkflowDefinition Chain(params GraphStep[] steps) => Canvas("start", null, steps);

    public static WorkflowDefinition Body(params GraphStep[] steps) => Canvas("bin", "bout", steps);

    public static GraphStep IfElse(string id, object condition, WorkflowDefinition then, WorkflowDefinition otherwise) => new(id, "IfElse")
    {
        Config = new Dictionary<string, object?> { ["Condition"] = condition },
        Bodies = new Dictionary<string, WorkflowDefinition> { ["Then"] = then, ["Else"] = otherwise },
    };

    public static GraphStep ForLoop(string id, int to, WorkflowDefinition body) => new(id, "ForLoop")
    {
        Config = new Dictionary<string, object?> { ["To"] = to },
        Bodies = new Dictionary<string, WorkflowDefinition> { ["Body"] = body },
    };

    public static GraphStep TryCatch(string id, WorkflowDefinition tryBody, WorkflowDefinition catchBody, WorkflowDefinition finallyBody) => new(id, "TryCatch")
    {
        Bodies = new Dictionary<string, WorkflowDefinition> { ["Try"] = tryBody, ["Catch"] = catchBody, ["Finally"] = finallyBody },
    };

    private static WorkflowDefinition Canvas(string input, string? output, GraphStep[] steps)
    {
        var nodes = new List<WorkflowNodeDefinition>
        {
            new() { Id = input, BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
        };
        var edges = new List<WorkflowConnectionDefinition>();
        var previous = input;
        foreach (var step in steps)
        {
            nodes.Add(new WorkflowNodeDefinition
            {
                Id = step.Id,
                BlockTypeId = step.BlockTypeId,
                Config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(step.Config)),
                TypeArguments = step.TypeArguments?.ToDictionary(pair => pair.Key, pair => pair.Value),
                ErrorPolicy = step.ErrorPolicy,
                SubCanvases = step.Bodies?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            });
            var mappings = step.Literals.ToDictionary(
                pair => pair.Key, pair => (object)new { type = "literal", literalValue = pair.Value });
            edges.Add(new WorkflowConnectionDefinition
            {
                Id = $"edge-{step.Id}",
                SourceNodeId = previous,
                TargetNodeId = step.Id,
                Mappings = JsonSerializer.SerializeToElement(mappings),
            });
            foreach (var wire in (step.Wires ?? new Dictionary<string, (string Source, string Output)>()).GroupBy(pair => pair.Value.Source))
            {
                edges.Add(new WorkflowConnectionDefinition
                {
                    Id = $"wires-{step.Id}-{wire.Key}",
                    SourceNodeId = wire.Key,
                    TargetNodeId = step.Id,
                    Mappings = JsonSerializer.SerializeToElement(wire.ToDictionary(
                        pair => pair.Key, pair => (object)new { type = "direct", sourceOutputName = pair.Value.Output })),
                });
            }

            previous = step.Id;
        }

        if (output is not null)
            nodes.Add(new WorkflowNodeDefinition { Id = output, BlockTypeId = WorkflowGraphHelpers.WorkflowOutputBlockTypeId });

        return new WorkflowDefinition { Nodes = [.. nodes], Edges = [.. edges] };
    }
}
