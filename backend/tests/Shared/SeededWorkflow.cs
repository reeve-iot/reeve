using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReeveWorkflow.Core.Model;

namespace Reeve.Tests.Shared;

internal static class SeededWorkflow
{
    public const string StartOnly =
        """{"nodes":[{"id":"__workflow_input__","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""";

    public const string OneBlock =
        """{"nodes":[{"id":"__workflow_input__","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"work","blockTypeId":"Expression","position":{"x":100,"y":0},"configuration":{"Expression":"expr:1 + 1"}}],"edges":[{"id":"e0","sourceNodeId":"__workflow_input__","targetNodeId":"work","mappings":{}}]}""";

    private static readonly ConditionalWeakTable<Workflow, Documents> Seeded = new();

    public static Workflow New(Guid id, string name, string? description, string definitionJson,
        string? inputParametersJson, string? outputParametersJson, bool isEnabled, Guid createdByUserId,
        DateTimeOffset createdAtUtc, Guid? folderId = null, int? executionTimeoutSeconds = null,
        string? retryPolicyJson = null)
    {
        var workflow = new Workflow(id, name, description, createdByUserId, createdAtUtc,
            folderId is { } folder ? new Dictionary<string, string> { ["folderId"] = folder.ToString("D") } : null,
            executionTimeoutSeconds, retryPolicyJson);
        Seeded.Add(workflow, new Documents(WellFormed(definitionJson), inputParametersJson, outputParametersJson));
        return workflow;
    }

    public static string SeededDefinition(this Workflow workflow) => Of(workflow).Definition;

    public static string? SeededInputParameters(this Workflow workflow) => Of(workflow).Inputs;

    public static string? SeededOutputParameters(this Workflow workflow) => Of(workflow).Outputs;

    public static string WellFormed(string definitionJson)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(definitionJson);
        }
        catch (JsonException)
        {
            return definitionJson;
        }

        if (root is not JsonObject canvas || canvas["nodes"] is not JsonArray { Count: > 0 })
            return definitionJson;

        Fill(canvas);
        return root.ToJsonString();
    }

    private static void Fill(JsonObject canvas)
    {
        canvas["edges"] ??= new JsonArray();
        foreach (var node in canvas["nodes"]!.AsArray().OfType<JsonObject>())
        {
            node["position"] ??= new JsonObject { ["x"] = 0, ["y"] = 0 };
            node["configuration"] ??= new JsonObject();
            if (node["subCanvases"] is JsonObject subCanvases)
            {
                foreach (var subCanvas in subCanvases.Select(pair => pair.Value).OfType<JsonObject>())
                    Fill(subCanvas);
            }
        }

        foreach (var (edge, index) in canvas["edges"]!.AsArray().OfType<JsonObject>().Select((edge, index) => (edge, index)))
        {
            edge["id"] ??= $"e{index}";
            edge["mappings"] = edge["mappings"] is JsonArray listed ? Direct(listed) : edge["mappings"] ?? new JsonObject();
        }
    }

    private static JsonObject Direct(JsonArray pairs)
    {
        var mappings = new JsonObject();
        foreach (var pair in pairs.OfType<JsonObject>())
        {
            mappings[pair["targetInput"]!.GetValue<string>()] = new JsonObject
            {
                ["type"] = "direct",
                ["sourceOutputName"] = pair["sourceOutput"]!.GetValue<string>(),
            };
        }

        return mappings;
    }

    private static Documents Of(Workflow workflow) =>
        Seeded.TryGetValue(workflow, out var documents)
            ? documents
            : throw new InvalidOperationException("The workflow was not built by SeededWorkflow.New.");

    private sealed record Documents(string Definition, string? Inputs, string? Outputs);
}
