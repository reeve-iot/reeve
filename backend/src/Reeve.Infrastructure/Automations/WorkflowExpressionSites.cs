using System.Text.Json;
using System.Text.Json.Nodes;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Automations;

internal sealed record WorkflowExpressionSite(
    string NodeId,
    IReadOnlyList<CanvasPathSegment> CanvasPath,
    string Field,
    JsonObject Holder,
    string Key,
    string Text);

internal static class WorkflowExpressionSites
{
    private const string LiteralKey = "literalValue";

    private static readonly JsonNodeOptions AnyCase = new() { PropertyNameCaseInsensitive = true };

    internal static (JsonNode Document, IReadOnlyList<WorkflowExpressionSite> Sites)? Read(string definitionJson)
    {
        try
        {
            if (JsonNode.Parse(definitionJson, AnyCase) is not JsonObject document)
                return null;
            var sites = new List<WorkflowExpressionSite>();
            Walk(document, [], sites);
            return (document, sites);
        }
        catch (Exception unreadable) when (unreadable is JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static void Walk(JsonObject canvas, IReadOnlyList<CanvasPathSegment> path, List<WorkflowExpressionSite> sites)
    {
        foreach (var node in Objects(canvas["nodes"]))
        {
            var id = TextOf(node["id"]) ?? string.Empty;
            if (node["configuration"] is JsonObject configuration)
                Add(sites, id, path, configuration, [.. configuration.Select(entry => (entry.Key, entry.Key))]);
            if (node["subCanvases"] is not JsonObject subCanvases)
                continue;
            foreach (var (branch, sub) in subCanvases.ToList())
            {
                if (sub is JsonObject child)
                    Walk(child, [.. path, new CanvasPathSegment(id, branch)], sites);
            }
        }

        foreach (var edge in Objects(canvas["edges"]))
            AddLiterals(sites, TextOf(edge["targetNodeId"]) ?? string.Empty, path, edge["mappings"] as JsonObject);
    }

    private static void AddLiterals(
        List<WorkflowExpressionSite> sites, string nodeId, IReadOnlyList<CanvasPathSegment> path, JsonObject? mappings)
    {
        foreach (var (input, mapping) in mappings?.ToList() ?? [])
        {
            if (mapping is JsonObject literal && string.Equals(TextOf(literal["type"]), "literal", StringComparison.OrdinalIgnoreCase))
                Add(sites, nodeId, path, literal, [(LiteralKey, input)]);
        }
    }

    private static void Add(
        List<WorkflowExpressionSite> sites, string nodeId, IReadOnlyList<CanvasPathSegment> path, JsonObject holder,
        IReadOnlyList<(string Key, string Field)> entries)
    {
        foreach (var (key, field) in entries)
        {
            if (TextOf(holder[key]) is { } text && ExpressionSource.IsExpression(text))
                sites.Add(new WorkflowExpressionSite(nodeId, path, field, holder, key, text));
        }
    }

    private static IEnumerable<JsonObject> Objects(JsonNode? array) => (array as JsonArray)?.OfType<JsonObject>() ?? [];

    private static string? TextOf(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
}
