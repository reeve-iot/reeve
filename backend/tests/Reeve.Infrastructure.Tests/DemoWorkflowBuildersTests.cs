using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public class DemoWorkflowBuildersTests
{
    private static JsonElement Roundtrip(object value)
    {
        var json = JsonSerializer.Serialize(value, DemoWorkflowBuilders.JsonOptions);
        return JsonDocument.Parse(json).RootElement;
    }

    [Fact]
    public void WorkflowInputNode_has_canonical_id_and_block_type()
    {
        var node = DemoWorkflowBuilders.WorkflowInputNode();

        node["id"].Should().Be("__workflow_input__");
        node["blockTypeId"].Should().Be("WorkflowInput");
    }

    [Fact]
    public void WorkflowInputNode_is_positioned_clear_of_the_canvas_toolbar()
    {
        var position = Roundtrip(DemoWorkflowBuilders.WorkflowInputNode()).GetProperty("position");

        position.GetProperty("x").GetDouble().Should().BeGreaterThan(0,
            "the input node needs a left margin so it clears the canvas toolbar");
        position.GetProperty("y").GetDouble().Should().BeGreaterThan(0,
            "the input node needs a top margin so it clears the canvas toolbar");
    }

    [Fact]
    public void Edge_emits_object_form_direct_mapping()
    {
        var edge = DemoWorkflowBuilders.Edge(
            "__workflow_input__", "n1", ("Target", DemoWorkflowBuilders.FromInput("Sensor")));

        var root = Roundtrip(edge);

        root.GetProperty("sourceNodeId").GetString().Should().Be("__workflow_input__");
        root.GetProperty("targetNodeId").GetString().Should().Be("n1");

        var mapping = root.GetProperty("mappings").GetProperty("Target");
        mapping.GetProperty("type").GetString().Should().Be("direct");
        mapping.GetProperty("sourceOutputName").GetString().Should().Be("Sensor");
    }

    [Fact]
    public void FromOutput_and_Literal_emit_expected_mapping_shapes()
    {
        var fromOutput = Roundtrip(DemoWorkflowBuilders.FromOutput("Value"));
        fromOutput.GetProperty("type").GetString().Should().Be("direct");
        fromOutput.GetProperty("sourceOutputName").GetString().Should().Be("Value");

        var literal = Roundtrip(DemoWorkflowBuilders.Literal(42));
        literal.GetProperty("type").GetString().Should().Be("literal");
        literal.GetProperty("literalValue").GetInt32().Should().Be(42);
    }

    [Fact]
    public void IfElseNode_has_subcanvases_passthrough_and_condition()
    {
        var node = DemoWorkflowBuilders.IfElseNode(
            id: "branch",
            conditionExpr: "Temp > 20",
            passthrough: new[] { "DeviceId" },
            then: (new List<object> { DemoWorkflowBuilders.NotifyNode("notify", "T", "M", "Info", x: 320) },
                   new List<object> { DemoWorkflowBuilders.Edge(DemoWorkflowBuilders.WorkflowInputId, "notify") }),
            els: null,
            x: 480);

        var root = Roundtrip(node);

        root.GetProperty("id").GetString().Should().Be("branch");
        root.GetProperty("blockTypeId").GetString().Should().Be("IfElse");
        root.GetProperty("configuration").GetProperty("Condition").GetString().Should().Be("Temp > 20");

        var passthrough = root.GetProperty("passthrough");
        passthrough.ValueKind.Should().Be(JsonValueKind.Array);
        passthrough.EnumerateArray().Select(e => e.GetString()).Should().ContainSingle().Which.Should().Be("DeviceId");

        var subCanvases = root.GetProperty("subCanvases");
        var then = subCanvases.GetProperty("Then");
        then.GetProperty("nodes").EnumerateArray().Should().NotBeEmpty();
        then.GetProperty("nodes")[0].GetProperty("blockTypeId").GetString().Should().Be("SendNotification");
        then.GetProperty("edges").EnumerateArray().Should().NotBeEmpty();

        var els = subCanvases.GetProperty("Else");
        els.GetProperty("nodes").EnumerateArray().Should().BeEmpty();
        els.GetProperty("edges").EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public void CSharpNode_serializes_ports_as_roundtrippable_json_strings()
    {
        var node = DemoWorkflowBuilders.CSharpNode(
            id: "calc",
            code: "return new { Result = In + 1 };",
            inPorts: new object[] { new { name = "In", type = "number" } },
            outPorts: new object[] { new { name = "Result", type = "number" } },
            x: 640);

        var root = Roundtrip(node);

        root.GetProperty("blockTypeId").GetString().Should().Be("CSharpScript");

        var config = root.GetProperty("configuration");
        config.GetProperty("Code").GetString().Should().Be("return new { Result = In + 1 };");

        var inPortsRaw = config.GetProperty("InputPorts");
        inPortsRaw.ValueKind.Should().Be(JsonValueKind.String);
        var inPorts = JsonDocument.Parse(inPortsRaw.GetString()!).RootElement;
        inPorts.ValueKind.Should().Be(JsonValueKind.Array);
        inPorts[0].GetProperty("name").GetString().Should().Be("In");
        inPorts[0].GetProperty("type").GetString().Should().Be("number");

        var outPortsRaw = config.GetProperty("OutputPorts");
        outPortsRaw.ValueKind.Should().Be(JsonValueKind.String);
        var outPorts = JsonDocument.Parse(outPortsRaw.GetString()!).RootElement;
        outPorts[0].GetProperty("name").GetString().Should().Be("Result");
    }

    [Fact]
    public void SetPropertyNode_binds_T_and_has_no_target_or_value_field()
    {
        var root = Roundtrip(DemoWorkflowBuilders.SetPropertyNode("set", "Number", x: 320, passthrough: ["Light"]));

        root.GetProperty("blockTypeId").GetString().Should().Be("SetProperty");
        root.GetProperty("typeArguments").GetProperty("T").GetString().Should().Be("Number");
        root.GetProperty("configuration").EnumerateObject().Should().BeEmpty();
        root.GetProperty("passthrough").EnumerateArray().Select(e => e.GetString()).Should().Equal("Light");
    }

    [Fact]
    public void Definition_always_prepends_the_synthetic_workflow_input_node()
    {
        var json = DemoWorkflowBuilders.Definition(
            nodes: new object[] { DemoWorkflowBuilders.ActivateSceneNode("scene", x: 320) },
            edges: new object[] { DemoWorkflowBuilders.Edge(DemoWorkflowBuilders.WorkflowInputId, "scene") });

        var root = JsonDocument.Parse(json).RootElement;
        var nodes = root.GetProperty("nodes");

        nodes[0].GetProperty("id").GetString().Should().Be("__workflow_input__");
        nodes[0].GetProperty("blockTypeId").GetString().Should().Be("WorkflowInput");
        nodes.EnumerateArray().Select(n => n.GetProperty("blockTypeId").GetString())
            .Should().Contain("ActivateScene");
        root.GetProperty("edges").EnumerateArray().Should().HaveCount(1);
    }

    [Fact]
    public void InputParams_emits_required_named_parameters()
    {
        var json = DemoWorkflowBuilders.InputParams(("Sensor", "device"), ("Threshold", "number"));

        var root = JsonDocument.Parse(json).RootElement;
        root.ValueKind.Should().Be(JsonValueKind.Array);
        root.GetArrayLength().Should().Be(2);

        var first = root[0];
        first.GetProperty("name").GetString().Should().Be("Sensor");
        first.GetProperty("displayName").GetString().Should().Be("Sensor");
        first.GetProperty("type").GetString().Should().Be("device");
        first.GetProperty("isRequired").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void GetPropertyNode_binds_T_and_has_no_target_field()
    {
        var root = Roundtrip(DemoWorkflowBuilders.GetPropertyNode("read", "Boolean", x: 160));

        root.GetProperty("blockTypeId").GetString().Should().Be("GetProperty");
        root.GetProperty("typeArguments").GetProperty("T").GetString().Should().Be("Boolean");
        root.GetProperty("configuration").EnumerateObject().Should().BeEmpty();
    }

    [Fact]
    public void A_node_built_without_type_arguments_carries_none()
    {
        Roundtrip(DemoWorkflowBuilders.ActivateSceneNode("scene", x: 160)).TryGetProperty("typeArguments", out _).Should().BeFalse();
    }

    [Fact]
    public void IfElseReturnsValue_demo_definition_declares_output_port_and_wires_WorkflowOutput()
    {
        var defJson = DemoWorkflowBuilders.IfElseReturnsValueDefinition();
        var root = JsonDocument.Parse(defJson).RootElement;
        var nodes = root.GetProperty("nodes").EnumerateArray().ToList();
        var edges = root.GetProperty("edges").EnumerateArray().ToList();

        var ifElseNode = nodes.FirstOrDefault(n => n.GetProperty("blockTypeId").GetString() == "IfElse");
        ifElseNode.ValueKind.Should().NotBe(JsonValueKind.Undefined, "definition must contain an IfElse node");

        ifElseNode.TryGetProperty("outputPorts", out var outputPorts).Should().BeTrue("IfElse node must carry outputPorts");
        outputPorts.ValueKind.Should().Be(JsonValueKind.Array);
        outputPorts.GetArrayLength().Should().BeGreaterThan(0, "at least one declared output port is required");

        var firstPort = outputPorts[0];
        firstPort.GetProperty("name").GetString().Should().NotBeNullOrEmpty("declared port must have a name");
        firstPort.TryGetProperty("sources", out var sources).Should().BeTrue("declared port must carry branch sources");
        sources.TryGetProperty("Then", out var thenSrc).Should().BeTrue("Then branch must be mapped in sources");
        thenSrc.GetString().Should().NotBeNullOrEmpty("Then branch source key must not be empty");

        var woNode = nodes.FirstOrDefault(n => n.GetProperty("blockTypeId").GetString() == "WorkflowOutput");
        woNode.ValueKind.Should().NotBe(JsonValueKind.Undefined, "definition must contain a top-level WorkflowOutput node");

        var ifElseId = ifElseNode.GetProperty("id").GetString();
        var woId = woNode.GetProperty("id").GetString();
        var wiringEdge = edges.FirstOrDefault(e =>
            e.GetProperty("sourceNodeId").GetString() == ifElseId &&
            e.GetProperty("targetNodeId").GetString() == woId);
        wiringEdge.ValueKind.Should().NotBe(JsonValueKind.Undefined,
            "an edge from the IfElse node to the WorkflowOutput node must exist");
    }
}
