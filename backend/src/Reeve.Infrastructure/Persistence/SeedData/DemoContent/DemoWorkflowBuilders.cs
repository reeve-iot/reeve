using System.Text.Json;

namespace Reeve.Infrastructure.Persistence.SeedData.DemoContent;

internal static class DemoWorkflowBuilders
{
    private const string ResultPort = "Result";

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal const string WorkflowInputId = "__workflow_input__";

    internal static string InputParams(params (string Name, string Type)[] ps) =>
        JsonSerializer.Serialize(
            ps.Select(p => new { name = p.Name, displayName = p.Name, type = p.Type, isRequired = true }),
            JsonOptions);

    internal static string OutputParams(params (string Name, string Type)[] ps) =>
        JsonSerializer.Serialize(ps.Select(p => new { name = p.Name, displayName = p.Name, type = p.Type }), JsonOptions);

    internal static Dictionary<string, object?> NodeDict(
        string id,
        string blockTypeId,
        object? configuration = null,
        Dictionary<string, object?>? subCanvases = null,
        string[]? passthrough = null,
        object[]? outputPorts = null,
        int x = 160,
        int y = 160,
        Dictionary<string, string>? typeArguments = null)
    {
        var d = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["blockTypeId"] = blockTypeId,
            ["position"] = new { x, y },
            ["configuration"] = configuration ?? new Dictionary<string, object?>(),
        };

        if (subCanvases != null)
        {
            d["subCanvases"] = subCanvases;
        }

        if (passthrough != null)
        {
            d["passthrough"] = passthrough;
        }

        if (outputPorts != null)
        {
            d["outputPorts"] = outputPorts;
        }

        if (typeArguments != null)
        {
            d["typeArguments"] = typeArguments;
        }

        return d;
    }

    internal static Dictionary<string, object?> WorkflowInputNode() =>
        new()
        {
            ["id"] = WorkflowInputId,
            ["blockTypeId"] = "WorkflowInput",
            ["position"] = new { x = 50, y = 160 },
            ["configuration"] = new Dictionary<string, object?>(),
        };

    internal static object FromInput(string paramName) => new { type = "direct", sourceOutputName = paramName };

    internal static object FromOutput(string sourceOutput) => new { type = "direct", sourceOutputName = sourceOutput };

    internal static object Literal(object? v) => new { type = "literal", literalValue = v };

    internal static Dictionary<string, object?> Edge(
        string source, string target, params (string TargetInput, object Mapping)[] maps) =>
        new()
        {
            ["id"] = $"e_{source}_{target}",
            ["sourceNodeId"] = source,
            ["targetNodeId"] = target,
            ["mappings"] = maps.ToDictionary(m => m.TargetInput, m => m.Mapping),
        };

    internal static Dictionary<string, object?> ActivateSceneNode(string id, int x) =>
        NodeDict(id, "ActivateScene", x: x);

    internal static Dictionary<string, object?> GetPropertyNode(string id, string term, int x) =>
        NodeDict(id, "GetProperty", typeArguments: TypeArguments(term), x: x);

    internal static Dictionary<string, object?> SetPropertyNode(string id, string term, int x, string[]? passthrough = null) =>
        NodeDict(id, "SetProperty", passthrough: passthrough, typeArguments: TypeArguments(term), x: x);

    private static Dictionary<string, string> TypeArguments(string term) => new() { ["T"] = term };

    internal static Dictionary<string, object?> NotifyNode(string id, string title, string message, string level, int x, string[]? passthrough = null) =>
        NodeDict(
            id,
            "SendNotification",
            configuration: new Dictionary<string, object?>
            {
                ["Title"] = title,
                ["Message"] = message,
                ["Level"] = level,
            },
            passthrough: passthrough,
            x: x);

    internal static Dictionary<string, object?> WaitNode(string id, int ms, string[]? passthrough, int x) =>
        NodeDict(
            id,
            "WaitForDuration",
            configuration: new Dictionary<string, object?> { ["DurationMs"] = ms },
            passthrough: passthrough,
            x: x);

    internal static Dictionary<string, object?> IfElseNode(
        string id,
        string conditionExpr,
        string[] passthrough,
        (List<object> Nodes, List<object> Edges) then,
        (List<object> Nodes, List<object> Edges)? els,
        int x,
        object[]? outputPorts = null) =>
        NodeDict(
            id,
            "IfElse",
            configuration: new Dictionary<string, object?> { ["Condition"] = conditionExpr },
            subCanvases: new Dictionary<string, object?>
            {
                ["Then"] = new { nodes = then.Nodes, edges = then.Edges },
                ["Else"] = new { nodes = els?.Nodes ?? new List<object>(), edges = els?.Edges ?? new List<object>() },
            },
            passthrough: passthrough,
            outputPorts: outputPorts,
            x: x);

    internal static Dictionary<string, object?> CSharpNode(string id, string code, object[] inPorts, object[] outPorts, int x) =>
        NodeDict(
            id,
            "CSharpScript",
            configuration: new Dictionary<string, object?>
            {
                ["Code"] = code,
                ["InputPorts"] = JsonSerializer.Serialize(inPorts, JsonOptions),
                ["OutputPorts"] = JsonSerializer.Serialize(outPorts, JsonOptions),
            },
            x: x);

    internal static Dictionary<string, object?> SubWorkflowNode(string id, Guid childWorkflowId, int x) =>
        NodeDict(
            id,
            "SubWorkflow",
            configuration: new Dictionary<string, object?> { ["WorkflowId"] = childWorkflowId.ToString() },
            x: x);

    internal static Dictionary<string, object?> GetDevicesNode(string id, string deviceType, int x) =>
        NodeDict(
            id,
            "GetDevices",
            configuration: new Dictionary<string, object?> { ["DeviceType"] = deviceType },
            x: x);

    internal static Dictionary<string, object?> IterateOverNode(string id, (List<object> Nodes, List<object> Edges) body, int x) =>
        NodeDict(
            id,
            "IterateOver",
            subCanvases: new Dictionary<string, object?> { ["Body"] = new { nodes = body.Nodes, edges = body.Edges } },
            x: x);

    internal static Dictionary<string, object?> SubCanvasInputNode() => WorkflowInputNode();

    internal static Dictionary<string, object?> WorkflowOutputNode(string id = "wo", int x = 0) =>
        new()
        {
            ["id"] = id,
            ["blockTypeId"] = "WorkflowOutput",
            ["position"] = new { x, y = 160 },
            ["configuration"] = new Dictionary<string, object?>(),
        };

    internal static Dictionary<string, object?> BranchOutputNode(string id = "branch_out", int x = 720) =>
        WorkflowOutputNode(id, x);

    internal static string IfElseReturnsValueDefinition()
    {
        var B = WorkflowInputId;

        var outputPort = new
        {
            name = ResultPort,
            displayName = ResultPort,
            type = "String",
            sources = new Dictionary<string, string>
            {
                ["Then"] = ResultPort,
                ["Else"] = ResultPort,
            }
        };

        var thenBranchOutput = BranchOutputNode("t_out", 720);
        var thenNodes = new List<object> { SubCanvasInputNode(), thenBranchOutput };
        var thenEdges = new List<object>
        {
            Edge(B, "t_out", (ResultPort, Literal("positive"))),
        };

        var elseBranchOutput = BranchOutputNode("e_out", 720);
        var elseNodes = new List<object> { SubCanvasInputNode(), elseBranchOutput };
        var elseEdges = new List<object>
        {
            Edge(B, "e_out", (ResultPort, Literal("not-positive"))),
        };

        var ifn = IfElseNode(
            id: "ifn",
            conditionExpr: "expr: ${parameter.Label} > 0",
            passthrough: [],
            then: (thenNodes, thenEdges),
            els: (elseNodes, elseEdges),
            x: 480,
            outputPorts: [outputPort]);

        var wo = WorkflowOutputNode("wo", 800);

        return Definition(
            new object[] { ifn, wo },
            new[]
            {
                Edge(B, "ifn"),
                Edge("ifn", "wo", (ResultPort, FromOutput(ResultPort))),
            });
    }

    internal static string Definition(IEnumerable<object> nodes, IEnumerable<object> edges) =>
        JsonSerializer.Serialize(
            new { nodes = new List<object> { WorkflowInputNode() }.Concat(nodes), edges },
            JsonOptions);
}
