using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Devices.ModelFindings;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class WorkflowInputTracerTests
{
    private static readonly Guid Child = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private static object Node(string id, string type, object? configuration = null, Dictionary<string, object>? sub = null) =>
        new { id, blockTypeId = type, configuration, subCanvases = sub };

    private static object Edge(string from, string to, params (string Source, string Target)[] wires) =>
        new
        {
            id = $"{from}-{to}",
            sourceNodeId = from,
            targetNodeId = to,
            mappings = wires.ToDictionary(w => w.Target, w => new { type = "direct", sourceOutputName = w.Source }),
        };

    private static WorkflowNodeRef At(string id, params (string Node, string Branch)[] canvas) =>
        new(canvas.Aggregate(CanvasPath.Root, (path, step) => path.Child(step.Node, step.Branch)), id);

    private static string Canvas(object[] nodes, params object[] edges) => JsonSerializer.Serialize(Canvas0(nodes, edges));

    private static object Canvas0(object[] nodes, params object[] edges) => new { nodes, edges };

    [Fact]
    public void Input_wired_to_the_device_and_key_ports_of_a_write_reaches_both()
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("set", "SetDeviceState")],
            Edge("in", "set", ("lamp", "DeviceId"), ("key", "CanonicalCapabilityKey"), ("level", "Value")));

        WorkflowInputTracer.Trace(json).Reaches.Should().BeEquivalentTo(
        [
            new WorkflowInputReach("lamp", At("set"), "SetDeviceState", TracedPort.Device, true),
            new WorkflowInputReach("key", At("set"), "SetDeviceState", TracedPort.Key, true),
        ]);
    }

    [Fact]
    public void An_invalid_static_workflow_id_does_not_hide_valid_input_reaches()
    {
        var json = "{\"nodes\":[{\"id\":\"in\",\"blockTypeId\":\"WorkflowInput\"},{\"id\":\"get\",\"blockTypeId\":\"GetDeviceBoolProperty\"},{\"id\":\"call\",\"blockTypeId\":\"SubWorkflow\",\"configuration\":{\"WorkflowId\":\"\\uD800\"}}],\"edges\":[{\"sourceNodeId\":\"in\",\"targetNodeId\":\"get\",\"mappings\":{\"Device\":{\"type\":\"direct\",\"sourceOutputName\":\"lamp\"}}}]}";

        WorkflowInputTracer.Trace(json).Reaches.Should().ContainSingle()
            .Which.Should().Be(new WorkflowInputReach("lamp", At("get"), "GetDeviceBoolProperty", TracedPort.Device, false));
    }

    [Theory]
    [InlineData("GetDeviceBoolProperty")]
    [InlineData("GetDeviceStringProperty")]
    [InlineData("GetDeviceIntProperty")]
    [InlineData("GetDeviceNumberProperty")]
    public void Input_wired_to_a_read_block_reaches_its_device_port_as_a_read(string block)
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("get", block)],
            Edge("in", "get", ("lamp", "Device")));

        WorkflowInputTracer.Trace(json).Reaches.Should().ContainSingle()
            .Which.Should().Be(new WorkflowInputReach("lamp", At("get"), block, TracedPort.Device, false));
    }

    [Fact]
    public void Input_reaches_a_block_inside_an_inline_branch_through_the_container_port()
    {
        var branch = Canvas0(
            [Node("bin", "WorkflowInput"), Node("inner", "SetDeviceState")],
            Edge("bin", "inner", ("Target", "DeviceId")));
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("if", "If", sub: new() { ["then"] = branch })],
            Edge("in", "if", ("lamp", "Target")));

        WorkflowInputTracer.Trace(json).Reaches.Should().ContainSingle()
            .Which.Should().Be(new WorkflowInputReach("lamp", At("inner", ("if", "then")), "SetDeviceState", TracedPort.Device, true));
    }

    [Fact]
    public void Branch_input_that_the_container_was_not_given_reaches_nothing()
    {
        var branch = Canvas0(
            [Node("bin", "WorkflowInput"), Node("inner", "SetDeviceState")],
            Edge("bin", "inner", ("Other", "DeviceId")));
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("if", "If", sub: new() { ["then"] = branch })],
            Edge("in", "if", ("lamp", "Target")));

        WorkflowInputTracer.Trace(json).Reaches.Should().BeEmpty();
    }

    [Fact]
    public void Input_that_reaches_no_scanned_port_yields_nothing()
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("set", "SetDeviceState"), Node("log", "Log")],
            Edge("in", "set", ("level", "Value")),
            Edge("in", "log", ("lamp", "Message")));

        var trace = WorkflowInputTracer.Trace(json);

        trace.Reaches.Should().BeEmpty();
        trace.PassedOn.Should().BeEmpty();
    }

    [Fact]
    public void Wire_from_another_blocks_output_is_not_followed()
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("pick", "Select"), Node("set", "SetDeviceState")],
            Edge("in", "pick", ("lamp", "Value")),
            Edge("pick", "set", ("Value", "DeviceId")));

        WorkflowInputTracer.Trace(json).Reaches.Should().BeEmpty();
    }

    [Fact]
    public void Block_the_input_reaches_directly_is_reported_even_when_another_wire_feeds_a_different_port()
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("pick", "Select"), Node("set", "SetDeviceState")],
            Edge("in", "set", ("lamp", "DeviceId")),
            Edge("pick", "set", ("Value", "CanonicalCapabilityKey")));

        WorkflowInputTracer.Trace(json).Reaches.Should().ContainSingle()
            .Which.Port.Should().Be(TracedPort.Device);
    }

    [Fact]
    public void Several_inputs_and_several_blocks_are_all_reported()
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("a", "SetDeviceState"), Node("b", "GetDeviceBoolProperty")],
            Edge("in", "a", ("first", "DeviceId"), ("second", "CanonicalCapabilityKey")),
            Edge("in", "b", ("first", "Device")));

        WorkflowInputTracer.Trace(json).Reaches.Should().BeEquivalentTo(
        [
            new WorkflowInputReach("first", At("a"), "SetDeviceState", TracedPort.Device, true),
            new WorkflowInputReach("second", At("a"), "SetDeviceState", TracedPort.Key, true),
            new WorkflowInputReach("first", At("b"), "GetDeviceBoolProperty", TracedPort.Device, false),
        ]);
    }

    [Fact]
    public void A_canvas_that_contains_itself_ends_the_trace()
    {
        var canvas = new WorkflowDefinition();
        var input = new WorkflowNodeDefinition { Id = "in", BlockTypeId = "WorkflowInput" };
        var container = new WorkflowNodeDefinition { Id = "loop", BlockTypeId = "ForEach", SubCanvases = new() { ["body"] = canvas } };
        var set = new WorkflowNodeDefinition { Id = "set", BlockTypeId = "SetDeviceState" };
        canvas.Nodes = [input, container, set];
        canvas.Edges =
        [
            new WorkflowConnectionDefinition
            {
                Id = "e1", SourceNodeId = "in", TargetNodeId = "loop",
                Mappings = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["lamp"] = new { type = "direct", sourceOutputName = "lamp" } }),
            },
            new WorkflowConnectionDefinition
            {
                Id = "e2", SourceNodeId = "in", TargetNodeId = "set",
                Mappings = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["DeviceId"] = new { type = "direct", sourceOutputName = "lamp" } }),
            },
        ];

        var trace = WorkflowInputTracer.Trace(canvas);

        trace.Reaches.Should().NotBeEmpty().And.OnlyContain(r => r.Node.NodeId == "set");
    }

    [Fact]
    public void Static_sub_workflow_reports_its_literal_arguments_from_configuration_and_literal_edges()
    {
        var json = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                Node("in", "WorkflowInput"),
                Node("call", "SubWorkflow", new { WorkflowId = Child.ToString(), Lamp = "11111111-1111-1111-1111-111111111111", Note = 5, Dyn = "expr: ${trigger.x}", Braces = "${plain}" }),
            },
            edges = new object[]
            {
                new
                {
                    id = "e", sourceNodeId = "in", targetNodeId = "call",
                    mappings = new Dictionary<string, object>
                    {
                        ["Key"] = new { type = "literal", literalValue = "light.isOn" },
                        ["Passed"] = new { sourceOutputName = "lamp" },
                    },
                },
            },
        });

        var trace = WorkflowInputTracer.Trace(json);

        trace.Calls.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Node = At("call"),
            WorkflowId = Child,
            LiteralArguments = new Dictionary<string, string>
            {
                ["Lamp"] = "11111111-1111-1111-1111-111111111111",
                ["Braces"] = "${plain}",
                ["Key"] = "light.isOn",
            },
        });
        trace.PassedOn.Should().ContainSingle().Which.Should().Be(new WorkflowInputPassOn("lamp", At("call"), Child, "Passed"));
    }

    [Fact]
    public void Literal_edge_replaces_the_configured_literal_and_a_wire_leaves_it_as_the_fallback()
    {
        var json = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                Node("in", "WorkflowInput"),
                Node("pick", "Select"),
                Node("call", "SubWorkflow", new { WorkflowId = Child.ToString(), Key = "a.b", Lamp = "x", Other = "y" }),
            },
            edges = new object[]
            {
                new
                {
                    id = "e1", sourceNodeId = "in", targetNodeId = "call",
                    mappings = new Dictionary<string, object>
                    {
                        ["Key"] = new { type = "literal", literalValue = "c.d" },
                        ["Other"] = new { type = "literal", literalValue = "expr: ${trigger.x}" },
                    },
                },
                Edge("pick", "call", ("Value", "Lamp")),
                Edge("in", "call", ("lamp", "Lamp")),
            },
        });

        var trace = WorkflowInputTracer.Trace(json);

        trace.Calls.Should().ContainSingle()
            .Which.LiteralArguments.Should().BeEquivalentTo(new Dictionary<string, string> { ["Key"] = "c.d", ["Lamp"] = "x" });
    }

    [Fact]
    public void Configuration_the_engine_never_passes_is_not_an_argument()
    {
        var json = Canvas(
            [Node("call", "SubWorkflow", new { WorkflowId = Child.ToString(), __designReference = "x", timeoutSeconds = "5", retryEnabled = "true", Lamp = "y" })]);

        WorkflowInputTracer.Trace(json).Calls.Should().ContainSingle()
            .Which.LiteralArguments.Should().BeEquivalentTo(new Dictionary<string, string> { ["Lamp"] = "y" });
    }

    [Fact]
    public void Nodes_with_the_same_id_on_the_root_and_in_branches_are_told_apart()
    {
        var thenBranch = Canvas0(
            [Node("bin", "WorkflowInput"), Node("set", "SetDeviceState"), Node("call", "SubWorkflow", new { WorkflowId = Child.ToString() })],
            Edge("bin", "set", ("Target", "DeviceId")),
            Edge("bin", "call", ("Target", "Passed")));
        var elseBranch = Canvas0(
            [Node("bin", "WorkflowInput"), Node("set", "SetDeviceState"), Node("call", "SubWorkflow", new { WorkflowId = Child.ToString() })],
            Edge("bin", "set", ("Target", "DeviceId")),
            Edge("bin", "call", ("Target", "Passed")));
        var json = Canvas(
            [
                Node("in", "WorkflowInput"), Node("set", "SetDeviceState"), Node("call", "SubWorkflow", new { WorkflowId = Child.ToString() }),
                Node("if", "IfElse", sub: new() { ["Then"] = thenBranch, ["Else"] = elseBranch }),
            ],
            Edge("in", "set", ("lamp", "DeviceId")),
            Edge("in", "call", ("lamp", "Passed")),
            Edge("in", "if", ("lamp", "Target")));

        var trace = WorkflowInputTracer.Trace(json);

        trace.Reaches.Select(r => r.Node).Should().BeEquivalentTo([At("set"), At("set", ("if", "Then")), At("set", ("if", "Else"))]);
        trace.PassedOn.Select(p => p.Node).Should().BeEquivalentTo([At("call"), At("call", ("if", "Then")), At("call", ("if", "Else"))]);
        trace.Calls.Select(c => c.Node).Should().BeEquivalentTo([At("call"), At("call", ("if", "Then")), At("call", ("if", "Else"))]);
    }

    [Fact]
    public void Same_node_id_under_different_containers_is_told_apart()
    {
        var json = Canvas(
            [
                Node("in", "WorkflowInput"),
                Node("a", "IfElse", sub: new() { ["Then"] = Canvas0([Node("bin", "WorkflowInput"), Node("x", "SetDeviceState")], Edge("bin", "x", ("Target", "DeviceId"))) }),
                Node("b", "IfElse", sub: new() { ["Then"] = Canvas0([Node("bin", "WorkflowInput"), Node("x", "SetDeviceState")], Edge("bin", "x", ("Target", "DeviceId"))) }),
            ],
            Edge("in", "a", ("lamp", "Target")),
            Edge("in", "b", ("lamp", "Target")));

        WorkflowInputTracer.Trace(json).Reaches.Select(r => r.Node).Should().BeEquivalentTo([At("x", ("a", "Then")), At("x", ("b", "Then"))]);
    }

    [Fact]
    public void Nested_containers_carry_the_root_input_down_two_levels()
    {
        var innermost = Canvas0([Node("iin", "WorkflowInput"), Node("deep", "SetDeviceState")], Edge("iin", "deep", ("Inner", "DeviceId")));
        var middle = Canvas0(
            [Node("min", "WorkflowInput"), Node("while", "WhileLoop", sub: new() { ["Body"] = innermost })],
            Edge("min", "while", ("Mid", "Inner")));
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("if", "IfElse", sub: new() { ["Then"] = middle })],
            Edge("in", "if", ("lamp", "Mid")));

        WorkflowInputTracer.Trace(json).Reaches.Should().ContainSingle()
            .Which.Should().Be(new WorkflowInputReach("lamp", At("deep", ("if", "Then"), ("while", "Body")), "SetDeviceState", TracedPort.Device, true));
    }

    [Fact]
    public void Container_with_two_branches_reaches_into_both()
    {
        var then = Canvas0([Node("bin", "WorkflowInput"), Node("t", "SetDeviceState")], Edge("bin", "t", ("Target", "DeviceId")));
        var other = Canvas0([Node("bin", "WorkflowInput"), Node("e", "GetDeviceBoolProperty")], Edge("bin", "e", ("Target", "Device")));
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("if", "IfElse", sub: new() { ["Then"] = then, ["Else"] = other })],
            Edge("in", "if", ("lamp", "Target")));

        WorkflowInputTracer.Trace(json).Reaches.Select(r => r.Node).Should().BeEquivalentTo([At("t", ("if", "Then")), At("e", ("if", "Else"))]);
    }

    [Fact]
    public void Edges_that_cannot_carry_an_input_do_not_stop_the_edges_after_them()
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("pick", "Select"), Node("set", "SetDeviceState")],
            Edge("pick", "set", ("Value", "Value")),
            Edge("in", "set", ("lamp", "DeviceId")));

        WorkflowInputTracer.Trace(json).Reaches.Should().ContainSingle().Which.Node.Should().Be(At("set"));
    }

    [Fact]
    public void Unknown_branch_input_listed_before_a_known_one_does_not_hide_it()
    {
        var branch = Canvas0(
            [Node("bin", "WorkflowInput"), Node("inner", "SetDeviceState")],
            Edge("bin", "inner", ("Missing", "Value"), ("Target", "DeviceId")));
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("if", "IfElse", sub: new() { ["Then"] = branch })],
            Edge("in", "if", ("lamp", "Target")));

        WorkflowInputTracer.Trace(json).Reaches.Should().ContainSingle().Which.Node.Should().Be(At("inner", ("if", "Then")));
    }

    [Fact]
    public void Input_passed_on_inside_a_branch_is_reported_with_the_branch_node()
    {
        var branch = Canvas0(
            [Node("bin", "WorkflowInput"), Node("call", "SubWorkflow", new { WorkflowId = Child.ToString() })],
            Edge("bin", "call", ("Target", "Passed")));
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("if", "IfElse", sub: new() { ["Then"] = branch })],
            Edge("in", "if", ("lamp", "Target")));

        WorkflowInputTracer.Trace(json).PassedOn.Should().ContainSingle()
            .Which.Should().Be(new WorkflowInputPassOn("lamp", At("call", ("if", "Then")), Child, "Passed"));
    }

    [Fact]
    public void An_input_wired_twice_to_the_same_port_is_reported_once()
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("set", "SetDeviceState")],
            Edge("in", "set", ("lamp", "DeviceId")),
            Edge("in", "set", ("lamp", "DeviceId")));

        WorkflowInputTracer.Trace(json).Reaches.Should().ContainSingle();
    }

    [Fact]
    public void Canvases_that_contain_each_other_end_the_trace()
    {
        var outer = new WorkflowDefinition();
        var inner = new WorkflowDefinition();
        WorkflowNodeDefinition Input(string id) => new() { Id = id, BlockTypeId = "WorkflowInput" };
        WorkflowConnectionDefinition Wire(string id, string from, string to, string source, string target) => new()
        {
            Id = id, SourceNodeId = from, TargetNodeId = to,
            Mappings = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [target] = new { type = "direct", sourceOutputName = source } }),
        };
        outer.Nodes = [Input("in"), new() { Id = "a", BlockTypeId = "IfElse", SubCanvases = new() { ["Then"] = inner } }];
        outer.Edges = [Wire("e1", "in", "a", "lamp", "Target")];
        inner.Nodes = [Input("bin"), new() { Id = "b", BlockTypeId = "IfElse", SubCanvases = new() { ["Then"] = outer } }, new() { Id = "set", BlockTypeId = "SetDeviceState" }];
        inner.Edges = [Wire("e2", "bin", "b", "Target", "Target"), Wire("e3", "bin", "set", "Target", "DeviceId")];

        WorkflowInputTracer.Trace(outer).Reaches.Select(r => r.Node).Should().BeEquivalentTo([At("set", ("a", "Then"))]);
    }

    [Fact]
    public void A_canvas_shared_by_two_branches_is_walked_for_each_of_them()
    {
        var shared = new WorkflowDefinition();
        shared.Nodes = [new() { Id = "bin", BlockTypeId = "WorkflowInput" }, new() { Id = "set", BlockTypeId = "SetDeviceState" }, new() { Id = "call", BlockTypeId = "SubWorkflow", Config = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>($$"""{"WorkflowId":"{{Child}}"}""") }];
        shared.Edges = [new() { Id = "e", SourceNodeId = "bin", TargetNodeId = "set", Mappings = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["DeviceId"] = new { type = "direct", sourceOutputName = "Target" } }) }];
        var root = new WorkflowDefinition
        {
            Nodes =
            [
                new() { Id = "in", BlockTypeId = "WorkflowInput" },
                new() { Id = "if", BlockTypeId = "IfElse", SubCanvases = new() { ["Then"] = shared, ["Else"] = shared } },
            ],
            Edges = [new() { Id = "e0", SourceNodeId = "in", TargetNodeId = "if", Mappings = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["Target"] = new { type = "direct", sourceOutputName = "lamp" } }) }],
        };

        var trace = WorkflowInputTracer.Trace(root);

        trace.Reaches.Select(r => r.Node).Should().BeEquivalentTo([At("set", ("if", "Then")), At("set", ("if", "Else"))]);
        trace.Calls.Select(c => c.Node).Should().BeEquivalentTo([At("call", ("if", "Then")), At("call", ("if", "Else"))]);
    }

    [Theory]
    [InlineData("IterateOver", "Body", "Item")]
    [InlineData("IterateOver", "Body", "Index")]
    [InlineData("ForLoop", "Body", "Current")]
    [InlineData("TryCatch", "Catch", "Error")]
    [InlineData("TryCatch", "Catch", "Message")]
    public void Name_the_container_overwrites_does_not_carry_the_input_into_that_branch(string container, string branchName, string port)
    {
        var branch = Canvas0([Node("bin", "WorkflowInput"), Node("inner", "SetDeviceState")], Edge("bin", "inner", (port, "DeviceId")));
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("c", container, sub: new() { [branchName] = branch })],
            Edge("in", "c", ("lamp", port)));

        WorkflowInputTracer.Trace(json).Reaches.Should().BeEmpty();
    }

    [Fact]
    public void Container_block_id_differing_only_in_case_still_skips_the_names_it_overwrites()
    {
        var branch = Canvas0([Node("bin", "WorkflowInput"), Node("inner", "SetDeviceState")], Edge("bin", "inner", ("Item", "DeviceId")));
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("c", "iterateover", sub: new() { ["Body"] = branch })],
            Edge("in", "c", ("lamp", "Item")));

        WorkflowInputTracer.Trace(json).Reaches.Should().BeEmpty();
    }

    [Fact]
    public void Name_a_container_overwrites_in_one_branch_still_arrives_in_the_others()
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("c", "TryCatch", sub: new() { ["Try"] = Canvas0([Node("bin", "WorkflowInput"), Node("inner", "SetDeviceState")], Edge("bin", "inner", ("Error", "DeviceId"))), ["Catch"] = Canvas0([Node("bin", "WorkflowInput"), Node("inner", "SetDeviceState")], Edge("bin", "inner", ("Error", "DeviceId"))) })],
            Edge("in", "c", ("lamp", "Error")));

        WorkflowInputTracer.Trace(json).Reaches.Select(r => r.Node).Should().BeEquivalentTo([At("inner", ("c", "Try"))]);
    }

    [Theory]
    [InlineData("""{"WorkflowId":"${trigger.id}","Lamp":"x"}""")]
    [InlineData("""{"Lamp":"x"}""")]
    [InlineData("""{"WorkflowId":"not-a-guid","Lamp":"x"}""")]
    public void Sub_workflow_without_a_static_id_is_ignored(string configuration)
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("call", "SubWorkflow", JsonSerializer.Deserialize<JsonElement>(configuration))],
            Edge("in", "call", ("lamp", "Passed")));

        var trace = WorkflowInputTracer.Trace(json);

        trace.Calls.Should().BeEmpty();
        trace.PassedOn.Should().BeEmpty();
    }

    [Fact]
    public void Sub_workflow_whose_id_is_wired_is_ignored()
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("call", "SubWorkflow", new { WorkflowId = Child.ToString(), Lamp = "x" })],
            Edge("in", "call", ("which", "WorkflowId"), ("lamp", "Passed")));

        var trace = WorkflowInputTracer.Trace(json);

        trace.Calls.Should().BeEmpty();
        trace.PassedOn.Should().BeEmpty();
    }

    [Fact]
    public void Sub_workflow_inside_a_branch_is_found()
    {
        var branch = Canvas0([Node("call", "SubWorkflow", new { WorkflowId = Child.ToString(), Lamp = "x" })]);
        var json = Canvas([Node("in", "WorkflowInput"), Node("if", "If", sub: new() { ["then"] = branch })]);

        WorkflowInputTracer.Trace(json).Calls.Should().ContainSingle().Which.Node.Should().Be(At("call", ("if", "then")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{not json")]
    public void Unreadable_definition_traces_nothing(string? json)
    {
        WorkflowInputTracer.Trace(json).Should().Be(WorkflowInputTrace.Empty);
    }

    [Theory]
    [InlineData("GetCameraMediaUrl")]
    [InlineData("SendCameraNotification")]
    public void Input_wired_to_a_camera_blocks_device_port_reaches_it_as_device_only_and_other_ports_reach_nothing(string block)
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("cam", block)],
            Edge("in", "cam", ("lamp", "Device"), ("other", "EventId")));

        WorkflowInputTracer.Trace(json).Reaches.Should().ContainSingle()
            .Which.Should().Be(new WorkflowInputReach("lamp", At("cam"), block, TracedPort.DeviceOnly, false));
    }

    [Theory]
    [InlineData("SetProperty", true)]
    [InlineData("GetProperty", false)]
    [InlineData("WaitForProperty", false)]
    public void Input_wired_to_a_property_blocks_target_reaches_it_as_one_target(string block, bool write)
    {
        var json = Canvas(
            [Node("in", "WorkflowInput"), Node("step", block)],
            Edge("in", "step", ("light", "Target"), ("level", "Value"), ("check", "Predicate")));

        WorkflowInputTracer.Trace(json).Reaches.Should().ContainSingle()
            .Which.Should().Be(new WorkflowInputReach("light", At("step"), block, TracedPort.Target, write));
    }

    [Fact]
    public void A_property_blocks_retired_key_port_is_not_a_key()
    {
        var json = Canvas([Node("in", "WorkflowInput"), Node("step", "SetProperty")], Edge("in", "step", ("key", "CanonicalCapabilityKey")));

        WorkflowInputTracer.Trace(json).Reaches.Should().BeEmpty();
    }

    private static readonly Guid Lamp = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static object Literal(object value) => new { type = "literal", literalValue = value };

    private static string CallWith(Dictionary<string, object> mappings, params object[] more) => JsonSerializer.Serialize(new
    {
        nodes = new object[] { Node("in", "WorkflowInput"), Node("call", "SubWorkflow", new { WorkflowId = Child.ToString() }) },
        edges = new object[] { new { id = "e1", sourceNodeId = "in", targetNodeId = "call", mappings } }.Concat(more).ToArray(),
    });

    [Fact]
    public void A_sub_workflow_literal_target_is_a_property_argument_and_not_a_string_one()
    {
        var json = CallWith(new Dictionary<string, object>
        {
            ["Light"] = Literal(new { deviceId = Lamp.ToString("D"), key = "light.isOn" }),
            ["Name"] = Literal("hall"),
        });

        var call = WorkflowInputTracer.Trace(json).Calls.Should().ContainSingle().Subject;
        call.PropertyArguments.Should().BeEquivalentTo(new Dictionary<string, PropertyRef> { ["Light"] = new(Lamp, "light.isOn") });
        call.LiteralArguments.Should().BeEquivalentTo(new Dictionary<string, string> { ["Name"] = "hall" });
    }

    [Theory]
    [InlineData("{\"deviceId\":\"11111111-1111-1111-1111-111111111111\"}")]
    [InlineData("{\"deviceId\":\"11111111-1111-1111-1111-111111111111\",\"key\":\"light.isOn\",\"extra\":1}")]
    [InlineData("{\"deviceId\":\"11111111111111111111111111111111\",\"key\":\"light.isOn\"}")]
    [InlineData("\"11111111-1111-1111-1111-111111111111:light.isOn\"")]
    public void A_literal_the_targets_reader_refuses_is_no_property_argument(string literalJson)
    {
        var json = CallWith(new Dictionary<string, object> { ["Light"] = Literal(JsonDocument.Parse(literalJson).RootElement) });

        WorkflowInputTracer.Trace(json).Calls.Should().ContainSingle().Which.PropertyArguments.Should().BeEmpty();
    }

    [Fact]
    public void A_literal_target_with_a_second_mapping_on_its_input_is_no_property_argument()
    {
        var json = CallWith(new Dictionary<string, object> { ["Light"] = Literal(new { deviceId = Lamp.ToString("D"), key = "light.isOn" }) },
            Edge("in", "call", ("light", "Light")));

        WorkflowInputTracer.Trace(json).Calls.Should().ContainSingle().Which.PropertyArguments.Should().BeEmpty();
    }
}
