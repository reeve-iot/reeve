using System.Text.Json;
using System.Text.Json.Nodes;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations;

internal static class SubWorkflowReferences
{
    internal const string WorkflowIdKey = "WorkflowId";

    public static IReadOnlySet<Guid> Read(WorkflowDefinition definition)
    {
        var called = new HashSet<Guid>();
        Collect(definition, called);
        return called;
    }

    public static IReadOnlySet<Guid> Read(string? definitionJson)
    {
        var called = new HashSet<Guid>();
        if (string.IsNullOrWhiteSpace(definitionJson))
            return called;

        WorkflowDefinition? definition;
        try
        {
            definition = JsonSerializer.Deserialize<WorkflowDefinition>(definitionJson, WorkflowGraphHelpers.JsonOptions);
        }
        catch (JsonException)
        {
            return called;
        }

        if (definition is not null)
            Collect(definition, called);
        return called;
    }

    private static void Collect(WorkflowDefinition canvas, HashSet<Guid> called)
    {
        foreach (var node in canvas.Nodes ?? [])
        {
            if (node is null)
                continue;
            if (string.Equals(node.BlockTypeId, WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase)
                && node.Config is { } config
                && config.TryGetValue(WorkflowIdKey, out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var id))
            {
                called.Add(id);
            }

            foreach (var sub in (node.SubCanvases ?? []).Values)
            {
                if (sub is not null)
                    Collect(sub, called);
            }
        }
    }

    public static string Rewrite(string definitionJson, IReadOnlyDictionary<Guid, Guid> renamed)
    {
        if (renamed.Count == 0 || !Read(definitionJson).Any(renamed.ContainsKey))
            return definitionJson;

        var root = JsonNode.Parse(definitionJson)!;
        RewriteCanvas(root, renamed);
        return root.ToJsonString();
    }

    private static void RewriteCanvas(JsonNode canvas, IReadOnlyDictionary<Guid, Guid> renamed)
    {
        if (canvas["nodes"] is not JsonArray nodes)
            return;

        foreach (var node in nodes.OfType<JsonObject>())
        {
            if (string.Equals((string?)node["blockTypeId"], WorkflowGraphHelpers.SubWorkflowBlockTypeId, StringComparison.OrdinalIgnoreCase)
                && node["configuration"] is JsonObject configuration
                && configuration[WorkflowIdKey] is JsonValue value
                && value.TryGetValue<string>(out var text)
                && Guid.TryParse(text, out var id)
                && renamed.TryGetValue(id, out var target))
            {
                configuration[WorkflowIdKey] = target.ToString();
            }

            if (node["subCanvases"] is JsonObject subCanvases)
            {
                foreach (var (_, sub) in subCanvases)
                {
                    if (sub is not null)
                        RewriteCanvas(sub, renamed);
                }
            }
        }
    }
}
