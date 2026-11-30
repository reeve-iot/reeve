using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.ModelFindings;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class SubWorkflowArgumentReferencesTests
{
    private const string Channel3 = "switch.channels[3].isOn";
    private static readonly Guid CallerId = Guid.Parse("cccccccc-0000-0000-0000-000000000000");
    private static readonly Guid Lamp = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly IReadOnlyDictionary<Guid, string> Types = new Dictionary<Guid, string> { [Lamp] = "Switch" };

    private static Guid Id(int n) => new(n, 0, 0, [0, 0, 0, 0, 0, 0, 0, 2]);

    private static object Node(string id, string type, object? configuration = null, Dictionary<string, object>? sub = null) =>
        new { id, blockTypeId = type, configuration, subCanvases = sub };

    private static object Edge(string from, string to, params (string Source, string Target)[] wires) =>
        new { id = $"{from}-{to}", sourceNodeId = from, targetNodeId = to, mappings = wires.ToDictionary(w => w.Target, w => new { type = "direct", sourceOutputName = w.Source }) };

    private static object Canvas0(object[] nodes, params object[] edges) => new { nodes, edges };

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static object CallNode(string id, Guid target, object arguments)
    {
        var configuration = JsonSerializer.SerializeToElement(arguments).EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
        configuration["WorkflowId"] = target.ToString();
        return Node(id, "SubWorkflow", configuration);
    }

    private static string Child(string block, object? config = null, string devicePort = "DeviceId") => Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("step", block, config)], Edge("in", "step", ("Lamp", devicePort))));

    private static string SetsChannel3() => Child("SetDeviceState", new { CanonicalCapabilityKey = Channel3 });

    private static string CallerOf(Guid child, object arguments) =>
        Json(Canvas0([CallNode("call", child, arguments)]));

    private static WorkflowVersionView View(Guid id, string json) => WorkflowVersionView.Read(id, json)!;

    private static Func<Guid, WorkflowVersionView?> Views(params (Guid Id, string Json)[] versions)
    {
        var map = versions.ToDictionary(v => v.Id, v => WorkflowVersionView.Read(v.Id, v.Json));
        return id => map.GetValueOrDefault(id);
    }

    private static IReadOnlyList<DeviceReference> Read(string caller, params (Guid Id, string Json)[] versions) =>
        SubWorkflowArgumentReferences.Read(View(CallerId, caller), Views(versions), Types);

    private static DeviceModelFindingEvaluation Evaluate(IReadOnlyList<DeviceReference> references, DeviceRetirement? retired,
        params CapabilityAvailabilityDescriptor[] descriptors) =>
        DeviceModelRevalidator.EvaluateReferences(
            new DeviceModelScanInput(ScanSources.From(descriptors), new Dictionary<ChannelRenumberKey, int?>(), retired),
            references, RevalidationMode.Structural, ScanScope.Complete);

    [Fact]
    public void A_literal_device_id_reaching_a_channel_the_child_sets_raises_channel_missing_on_the_caller()
    {
        var references = Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), SetsChannel3()));

        var evaluation = Evaluate(references, null, new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(1, "one", "One", Controllable: true)],
            }]));

        var finding = evaluation.Findings.Should().ContainSingle(item => item.Code == "device.channel.missing").Subject;
        finding.Reference.ObjectType.Should().Be("workflow");
        finding.Reference.ObjectId.Should().Be(CallerId);
        finding.Reference.Reference.Should().Be($"node:call:input:Lamp:{Channel3}");
    }

    [Fact]
    public void The_literal_names_the_device_and_the_key_the_child_writes()
    {
        var references = Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), SetsChannel3()));

        references.Should().Contain(r => r.CapabilityKey == null && r.Kind == DeviceReferenceKind.Device && r.Reference == "node:call:input:Lamp" && r.DeviceId == Lamp);
        references.Should().ContainSingle(r => r.CapabilityKey == Channel3).Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    [Fact]
    public void An_invalid_configured_device_does_not_hide_a_valid_sibling_in_the_workflow_view()
    {
        var json = "{\"nodes\":[{\"id\":\"bad\",\"blockTypeId\":\"GetDeviceBoolProperty\",\"configuration\":{\"Device\":\"\\uD800\"}},{\"id\":\"good\",\"blockTypeId\":\"GetCameraMediaUrl\",\"configuration\":{\"Device\":\"" + Lamp + "\"}}],\"edges\":[]}";

        View(Id(1), json).Devices().Should().ContainSingle().Which.Should().Be(Lamp);
    }

    [Fact]
    public void An_unreadable_configured_key_does_not_hide_a_valid_sibling_input_reach()
    {
        var json = """
        {"nodes":[
          {"id":"in","blockTypeId":"WorkflowInput"},
          {"id":"bad","blockTypeId":"SetDeviceState","configuration":{"CanonicalCapabilityKey":"switch.isOn\uD800 a configured key that cannot be read"}},
          {"id":"good","blockTypeId":"SetDeviceState","configuration":{"CanonicalCapabilityKey":"switch.channels[3].isOn"}}],
         "edges":[
          {"sourceNodeId":"in","targetNodeId":"bad","mappings":{"DeviceId":{"type":"direct","sourceOutputName":"Lamp"}}},
          {"sourceNodeId":"in","targetNodeId":"good","mappings":{"DeviceId":{"type":"direct","sourceOutputName":"Lamp"}}}]}
        """;
        var uses = new List<BlockUse>();

        WorkflowInputWalk.Run(View(Id(1), json), 0, new Dictionary<string, SuppliedValue> { ["Lamp"] = new(Lamp.ToString(), "Lamp") },
            _ => null, uses.Add);

        uses.Should().HaveCount(2);
        uses.Single(use => use.Node.NodeId == "good").Keys.Should().ContainSingle().Which.Key.Should().Be(Channel3);
        uses.Single(use => use.Node.NodeId == "bad").Keys.Should().BeEmpty();
    }

    [Fact]
    public void A_literal_edge_argument_is_traced_like_a_configured_one()
    {
        var caller = Json(new
        {
            nodes = new[] { CallNode("call", Id(1), new { }) },
            edges = new object[]
            {
                new { id = "e", sourceNodeId = "x", targetNodeId = "call", mappings = new Dictionary<string, object> { ["Lamp"] = new { type = "literal", literalValue = Lamp.ToString() } } },
            },
        });

        Read(caller, (Id(1), SetsChannel3())).Should().Contain(r => r.CapabilityKey == Channel3);
    }

    [Fact]
    public void A_read_of_the_key_is_a_state_read_and_a_write_of_the_same_key_wins()
    {
        var reads = Child("GetDeviceBoolProperty", new { CanonicalCapabilityKey = Channel3 }, "Device");
        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), reads))
            .Should().ContainSingle(r => r.CapabilityKey == Channel3).Which.Kind.Should().Be(DeviceReferenceKind.StateRead);

        var both = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("get", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = Channel3 }), Node("set", "SetDeviceState", new { CanonicalCapabilityKey = Channel3 })],
            Edge("in", "get", ("Lamp", "Device")), Edge("in", "set", ("Lamp", "DeviceId"))));
        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), both))
            .Should().ContainSingle(r => r.CapabilityKey == Channel3).Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    [Fact]
    public void A_literal_key_argument_is_the_key_the_device_is_resolved_with()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = "switch.channels[9].isOn" })],
            Edge("in", "step", ("Lamp", "DeviceId"), ("Channel", "CanonicalCapabilityKey"))));

        var references = Read(CallerOf(Id(1), new { Lamp = Lamp.ToString(), Channel = Channel3 }), (Id(1), child));

        references.Should().ContainSingle(r => r.CapabilityKey != null).Which.CapabilityKey.Should().Be(Channel3);
        references.Should().NotContain(r => r.CapabilityKey == "switch.channels[9].isOn");
        references.Select(r => r.Reference).Should().BeEquivalentTo(["node:call:input:Lamp", $"node:call:input:Lamp:{Channel3}"]);
    }

    [Fact]
    public void A_key_that_is_not_canonical_for_the_device_type_keeps_only_the_device_reference()
    {
        var child = Child("SetDeviceState", new { CanonicalCapabilityKey = "vendor.raw" });

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), child)).Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Device);
    }

    [Fact]
    public void A_device_that_no_longer_exists_keeps_only_the_device_reference()
    {
        var references = SubWorkflowArgumentReferences.Read(View(CallerId, CallerOf(Id(1), new { Lamp = Lamp.ToString() })),
            Views((Id(1), SetsChannel3())), new Dictionary<Guid, string>());

        references.Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Device);
    }

    [Fact]
    public void An_argument_the_child_never_wires_to_a_device_port_references_nothing()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = Channel3 })],
            Edge("in", "step", ("Other", "DeviceId"))));

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), child)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("expr: ${trigger.deviceId}")]
    public void An_argument_that_is_not_a_literal_device_id_references_nothing(string value)
    {
        Read(CallerOf(Id(1), new { Lamp = value }), (Id(1), SetsChannel3())).Should().BeEmpty();
    }

    [Fact]
    public void A_child_that_has_no_current_version_references_nothing()
    {
        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() })).Should().BeEmpty();
    }

    [Fact]
    public void A_wired_workflow_id_is_not_followed()
    {
        var caller = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("call", "SubWorkflow", new { WorkflowId = Id(1).ToString(), Lamp = Lamp.ToString() })],
            Edge("in", "call", ("Which", "WorkflowId"))));

        Read(caller, (Id(1), SetsChannel3())).Should().BeEmpty();
    }

    [Fact]
    public void Each_call_node_is_its_own_reference_and_a_nested_call_carries_its_canvas_path()
    {
        var inner = Canvas0([CallNode("inner", Id(1), new { Lamp = Lamp.ToString() })]);
        var caller = Json(Canvas0(
            [CallNode("call", Id(1), new { Lamp = Lamp.ToString() }), Node("box", "IfElse", sub: new() { ["Then"] = inner })]));

        var references = Read(caller, (Id(1), SetsChannel3()));

        references.Select(r => r.Reference).Should().BeEquivalentTo([
            "node:call:input:Lamp", $"node:call:input:Lamp:{Channel3}",
            "node:inner:input:Lamp#box>Then", $"node:inner:input:Lamp:{Channel3}#box>Then",
        ]);
    }

    [Fact]
    public void Separator_characters_in_the_argument_name_are_escaped_so_two_arguments_never_share_a_reference()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = Channel3 })],
            Edge("in", "step", ("a:b", "DeviceId"))));

        var references = Read(CallerOf(Id(1), new Dictionary<string, string> { ["a:b"] = Lamp.ToString() }), (Id(1), child));

        references.Select(r => r.Reference).Should().Contain("node:call:input:a%3Ab");
    }

    private static string Hands(Guid next, string input = "Lamp", string toInput = "Lamp") => Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = next.ToString() })], Edge("in", "go", (input, toInput))));

    [Fact]
    public void An_input_the_child_passes_on_is_traced_into_the_grandchild_and_keeps_the_callers_reference()
    {
        var references = Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), Hands(Id(2))), (Id(2), SetsChannel3()));

        references.Select(r => r.Reference).Should().BeEquivalentTo(["node:call:input:Lamp", $"node:call:input:Lamp:{Channel3}"]);
        references.Should().NotBeEmpty().And.OnlyContain(r => r.ObjectId == CallerId);
    }

    [Fact]
    public void An_input_passed_on_under_another_name_follows_that_name()
    {
        var references = Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), Hands(Id(2), "Lamp", "Target")),
            (Id(2), Child("SetDeviceState", new { CanonicalCapabilityKey = Channel3 }).Replace("\"Lamp\"", "\"Target\"")));

        references.Should().Contain(r => r.CapabilityKey == Channel3);
    }

    [Fact]
    public void A_key_the_child_hands_the_grandchild_as_a_literal_or_as_its_own_input_decides_the_key()
    {
        var grandchild = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = "switch.channels[9].isOn" })],
            Edge("in", "step", ("Lamp", "DeviceId"), ("Channel", "CanonicalCapabilityKey"))));
        var literalInChild = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Id(2).ToString(), Channel = Channel3 })], Edge("in", "go", ("Lamp", "Lamp"))));
        var keyPassedThrough = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Id(2).ToString() })], Edge("in", "go", ("Lamp", "Lamp"), ("Key", "Channel"))));

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), literalInChild), (Id(2), grandchild))
            .Should().ContainSingle(r => r.CapabilityKey != null).Which.CapabilityKey.Should().Be(Channel3);
        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString(), Key = Channel3 }), (Id(1), keyPassedThrough), (Id(2), grandchild))
            .Should().ContainSingle(r => r.CapabilityKey != null).Which.CapabilityKey.Should().Be(Channel3);
    }

    [Fact]
    public void A_literal_the_child_passes_on_itself_is_not_a_reference_of_the_caller()
    {
        var child = Json(Canvas0([CallNode("go", Id(2), new { Lamp = Lamp.ToString() })]));

        Read(CallerOf(Id(1), new { Other = "x" }), (Id(1), child), (Id(2), SetsChannel3())).Should().BeEmpty();
    }

    private static (Guid Id, string Json)[] Chain(int length, Func<int, string>? last = null)
    {
        var versions = new List<(Guid, string)>();
        for (var i = 1; i < length; i++) versions.Add((Id(i), Hands(Id(i + 1))));
        versions.Add((Id(length), (last ?? (_ => SetsChannel3())).Invoke(length)));
        return versions.ToArray();
    }

    [Fact]
    public void A_block_in_the_workflow_at_the_engines_call_depth_is_reached()
    {
        var depth = WorkflowRunAdmission.MaxWorkflowCallDepth;

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), Chain(depth)).Should().Contain(r => r.CapabilityKey == Channel3);
    }

    [Fact]
    public void A_block_in_a_workflow_one_level_below_the_engines_call_depth_is_not_reached()
    {
        var depth = WorkflowRunAdmission.MaxWorkflowCallDepth;

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), Chain(depth + 1)).Should().BeEmpty();
    }

    [Fact]
    public void A_cycle_of_workflows_passing_the_device_to_each_other_ends_and_still_reports_the_block()
    {
        var sets = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = Channel3 }), Node("go", "SubWorkflow", new { WorkflowId = Id(1).ToString() })],
            Edge("in", "step", ("Lamp", "DeviceId")), Edge("in", "go", ("Lamp", "Lamp"))));

        var references = Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), Hands(Id(2))), (Id(2), sets));

        references.Select(r => r.Reference).Should().BeEquivalentTo(["node:call:input:Lamp", $"node:call:input:Lamp:{Channel3}"]);
    }

    [Fact]
    public void A_workflow_that_calls_itself_with_a_literal_ends()
    {
        var self = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = Channel3 }),
             CallNode("again", CallerId, new { Lamp = Lamp.ToString() })],
            Edge("in", "step", ("Lamp", "DeviceId"))));

        var references = SubWorkflowArgumentReferences.Read(View(CallerId, self), Views((CallerId, self)), Types);

        references.Select(r => r.Reference).Should().BeEquivalentTo(["node:again:input:Lamp", $"node:again:input:Lamp:{Channel3}"]);
    }

    [Fact]
    public void Many_paths_to_the_same_workflow_are_walked_once_not_once_per_path()
    {
        const int levels = 10;
        var versions = new List<(Guid, string)>();
        for (var i = 1; i < levels; i++)
        {
            var calls = Enumerable.Range(0, 6).Select(n => $"c{n}").ToArray();
            versions.Add((Id(i), Json(Canvas0(
                [Node("in", "WorkflowInput"), .. calls.Select(call => CallNode(call, Id(i + 1), new { }))],
                calls.Select(call => Edge("in", call, ("Lamp", "Lamp"))).ToArray()))));
        }
        versions.Add((Id(levels), SetsChannel3()));

        var watch = Stopwatch.StartNew();
        var references = Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), versions.ToArray());

        references.Should().Contain(r => r.CapabilityKey == Channel3);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("GetCameraMediaUrl")]
    [InlineData("SendCameraNotification")]
    public void A_literal_device_reaching_a_camera_blocks_device_port_references_the_device_alone(string block)
    {
        var child = Child(block, new { CanonicalCapabilityKey = Channel3 }, "Device");

        var references = Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), child));

        references.Should().ContainSingle().Which.Should().Match<DeviceReference>(r =>
            r.Kind == DeviceReferenceKind.Device && r.CapabilityKey == null && r.DeviceId == Lamp && r.Reference == "node:call:input:Lamp");
    }

    [Fact]
    public void A_camera_reference_can_only_ever_raise_device_replaced()
    {
        var references = Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), Child("GetCameraMediaUrl", null, "Device")));

        Evaluate(references, new DeviceRetirement(true)).Findings.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        Evaluate(references, null, new CapabilityAvailabilityDescriptor(DeviceType.Switch, [])).Findings.Should().BeEmpty();
    }

    [Fact]
    public void A_camera_two_levels_down_is_reached_through_the_pass_on()
    {
        var references = Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), Hands(Id(2))), (Id(2), Child("SendCameraNotification", null, "Device")));

        references.Should().ContainSingle().Which.Reference.Should().Be("node:call:input:Lamp");
    }

    [Fact]
    public void A_retired_device_passed_as_a_literal_raises_device_replaced_on_the_calling_node()
    {
        var references = Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), SetsChannel3()));

        var findings = Evaluate(references, new DeviceRetirement(true)).Findings;

        findings.Select(f => f.Code).Distinct().Should().Equal("device.replaced");
        findings.Select(f => f.Reference.Reference).Should().Contain("node:call:input:Lamp");
    }

    [Fact]
    public void A_literal_device_wired_only_to_a_key_port_is_not_a_device_reference()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState")], Edge("in", "step", ("Lamp", "CanonicalCapabilityKey"))));

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), child)).Should().BeEmpty();
    }

    [Fact]
    public void Every_literal_device_argument_of_a_call_is_traced_not_only_the_first()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("a", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "switch.channels[1].isOn" }),
             Node("b", "SetDeviceState", new { CanonicalCapabilityKey = Channel3 })],
            Edge("in", "a", ("First", "Device")), Edge("in", "b", ("Second", "DeviceId"))));

        var references = Read(CallerOf(Id(1), new { First = Id(8).ToString(), Second = Lamp.ToString() }), (Id(1), child));

        references.Select(r => r.Reference).Should().Contain($"node:call:input:Second:{Channel3}").And.Contain("node:call:input:First");
    }

    [Fact]
    public void Every_key_the_child_uses_with_the_device_is_a_reference_not_only_the_first()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("a", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "switch.channels[1].isOn" }),
             Node("b", "SetDeviceState", new { CanonicalCapabilityKey = Channel3 })],
            Edge("in", "a", ("Lamp", "Device")), Edge("in", "b", ("Lamp", "DeviceId"))));

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), child)).Select(r => r.CapabilityKey).Where(k => k != null)
            .Should().BeEquivalentTo(["switch.channels[1].isOn", Channel3]);
    }

    [Fact]
    public void A_literal_device_a_child_hands_to_two_workflows_is_traced_in_each_of_them()
    {
        var other = Child("SetDeviceState", new { CanonicalCapabilityKey = Channel3 }).Replace("\"Lamp\"", "\"Nothing\"");
        var hands = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("first", "SubWorkflow", new { WorkflowId = Id(2).ToString() }), Node("second", "SubWorkflow", new { WorkflowId = Id(3).ToString() })],
            Edge("in", "first", ("Lamp", "Lamp")), Edge("in", "second", ("Lamp", "Lamp"))));

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), hands), (Id(2), other), (Id(3), SetsChannel3()))
            .Should().Contain(r => r.CapabilityKey == Channel3);
    }

    [Fact]
    public void A_child_handing_the_device_to_two_inputs_of_one_workflow_traces_both_inputs()
    {
        var grandchild = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("a", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "switch.channels[1].isOn" }),
             Node("b", "SetDeviceState", new { CanonicalCapabilityKey = Channel3 })],
            Edge("in", "a", ("A", "Device")), Edge("in", "b", ("B", "DeviceId"))));
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Id(2).ToString() })],
            Edge("in", "go", ("Lamp", "A"), ("Lamp", "B"))));

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), child), (Id(2), grandchild)).Select(r => r.CapabilityKey).Where(k => k != null)
            .Should().BeEquivalentTo(["switch.channels[1].isOn", Channel3]);
    }

    [Fact]
    public void One_grandchild_called_with_two_different_keys_yields_both_keys()
    {
        var grandchild = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState")],
            Edge("in", "step", ("Lamp", "DeviceId"), ("Channel", "CanonicalCapabilityKey"))));
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"),
             Node("first", "SubWorkflow", new { WorkflowId = Id(2).ToString(), Channel = "switch.channels[1].isOn" }),
             Node("second", "SubWorkflow", new { WorkflowId = Id(2).ToString(), Channel = Channel3 })],
            Edge("in", "first", ("Lamp", "Lamp")), Edge("in", "second", ("Lamp", "Lamp"))));

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), child), (Id(2), grandchild)).Select(r => r.CapabilityKey).Where(k => k != null)
            .Should().BeEquivalentTo(["switch.channels[1].isOn", Channel3]);
    }

    [Fact]
    public void A_workflow_met_first_deep_and_then_shallow_is_followed_from_the_shallow_visit()
    {
        var versions = new List<(Guid, string)>
        {
            (Id(1), Json(Canvas0(
                [Node("in", "WorkflowInput"), Node("long", "SubWorkflow", new { WorkflowId = Id(2).ToString() }), Node("short", "SubWorkflow", new { WorkflowId = Id(9).ToString() })],
                Edge("in", "long", ("Lamp", "Lamp")), Edge("in", "short", ("Lamp", "Lamp"))))),
        };
        for (var i = 2; i < 9; i++) versions.Add((Id(i), Hands(Id(i + 1))));
        versions.Add((Id(9), Hands(Id(10))));
        versions.Add((Id(10), Hands(Id(11))));
        versions.Add((Id(11), SetsChannel3()));

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), versions.ToArray()).Should().Contain(r => r.CapabilityKey == Channel3);
    }

    private const string Channel = "Channel";
    private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly IReadOnlyDictionary<Guid, string> TwoSwitches = new Dictionary<Guid, string> { [Lamp] = "Switch", [Other] = "Switch" };

    private static string ConfiguredDeviceKeyWired(Guid device, string block = "SetDeviceState", string configuredKey = "switch.channels[9].isOn") =>
        Json(Canvas0([Node("in", "WorkflowInput"), Node("step", block, new Dictionary<string, string>
            {
                [block == "SetDeviceState" ? "DeviceId" : "Device"] = device.ToString(),
                ["CanonicalCapabilityKey"] = configuredKey,
            })],
            Edge("in", "step", (Channel, "CanonicalCapabilityKey"))));

    private static string HandsBoth(Guid next) => Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = next.ToString() })],
        Edge("in", "go", ("Lamp", "Lamp"), (Channel, Channel))));

    private static string HandsKey(Guid next) => Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = next.ToString() })], Edge("in", "go", (Channel, Channel))));

    private static IReadOnlyList<DeviceReference> ReadWith(IReadOnlyDictionary<Guid, string> types, string caller, params (Guid Id, string Json)[] versions) =>
        SubWorkflowArgumentReferences.Read(View(CallerId, caller), Views(versions), types);

    [Fact]
    public void A_configured_device_behind_an_iterate_item_wire_inside_a_branch_is_not_used()
    {
        var body = Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString(), CanonicalCapabilityKey = Channel3 })],
            Edge("in", "step", ("Item", "DeviceId"), ("Key", "CanonicalCapabilityKey")));
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("loop", "IterateOver", null, new Dictionary<string, object> { ["Body"] = body })],
            Edge("in", "loop", ("Key", "Key"))));

        ReadWith(TwoSwitches, CallerOf(Id(1), new { Key = Channel3 }), (Id(1), child)).Should().BeEmpty();
    }

    [Fact]
    public void A_configured_device_behind_a_wire_from_another_blocks_output_is_not_used()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("source", "GetCameraMediaUrl"), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString() })],
            Edge("in", "step", (Channel, "CanonicalCapabilityKey")), Edge("source", "step", ("Url", "DeviceId"))));

        ReadWith(TwoSwitches, CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), child)).Should().BeEmpty();
    }

    [Fact]
    public void A_configured_key_behind_an_unbound_workflow_input_wire_is_still_used()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = Channel3 })],
            Edge("in", "step", (Channel, "DeviceId"), ("Missing", "CanonicalCapabilityKey"))));

        ReadWith(TwoSwitches, CallerOf(Id(1), new { Channel = Lamp.ToString() }), (Id(1), child))
            .Should().ContainSingle(reference => reference.CapabilityKey == Channel3).Which.DeviceId.Should().Be(Lamp);
    }

    [Fact]
    public void A_configured_device_behind_an_unbound_workflow_input_wire_is_still_used()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString(), CanonicalCapabilityKey = Channel3 })],
            Edge("in", "step", ("Missing", "DeviceId"), ("Channel", "CanonicalCapabilityKey"))));

        ReadWith(TwoSwitches, CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), child))
            .Should().ContainSingle(reference => reference.CapabilityKey == Channel3).Which.DeviceId.Should().Be(Lamp);
    }

    [Fact]
    public void A_configured_device_with_no_wire_is_used()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString() })],
            Edge("in", "step", (Channel, "CanonicalCapabilityKey"))));

        ReadWith(TwoSwitches, CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), child))
            .Should().ContainSingle(reference => reference.CapabilityKey == Channel3).Which.DeviceId.Should().Be(Lamp);
    }

    [Fact]
    public void A_literal_key_reaching_a_block_whose_device_the_child_configures_is_the_callers_reference()
    {
        var references = Read(CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), ConfiguredDeviceKeyWired(Lamp)));

        var reference = references.Should().ContainSingle().Subject;
        reference.Reference.Should().Be($"node:call:input:Channel:{Channel3}");
        reference.ObjectType.Should().Be("workflow");
        reference.ObjectId.Should().Be(CallerId);
        reference.DeviceId.Should().Be(Lamp);
        reference.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    [Fact]
    public void A_literal_key_the_device_lost_raises_channel_missing_on_the_caller_though_the_device_is_the_childs()
    {
        var references = Read(CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), ConfiguredDeviceKeyWired(Lamp)));

        var evaluation = Evaluate(references, null, new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(1, "one", "One", Controllable: true)],
            }]));

        var finding = evaluation.Findings.Should().ContainSingle().Subject;
        finding.Code.Should().Be("device.channel.missing");
        finding.Reference.ObjectId.Should().Be(CallerId);
    }

    [Fact]
    public void A_literal_key_on_a_device_the_child_configures_adds_no_device_only_reference()
    {
        var references = Read(CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), ConfiguredDeviceKeyWired(Lamp)));

        references.Should().NotContain(reference => reference.Kind == DeviceReferenceKind.Device);
    }

    [Fact]
    public void A_literal_key_reads_when_the_block_reads()
    {
        Read(CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), ConfiguredDeviceKeyWired(Lamp, "GetDeviceBoolProperty")))
            .Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.StateRead);
    }

    [Fact]
    public void A_literal_key_that_is_not_canonical_for_the_childs_device_references_nothing()
    {
        Read(CallerOf(Id(1), new { Channel = "vendor.raw" }), (Id(1), ConfiguredDeviceKeyWired(Lamp))).Should().BeEmpty();
    }

    [Fact]
    public void A_literal_key_on_a_device_that_no_longer_exists_references_nothing()
    {
        ReadWith(new Dictionary<Guid, string>(), CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), ConfiguredDeviceKeyWired(Lamp))).Should().BeEmpty();
    }

    [Fact]
    public void A_literal_key_to_an_unwired_key_port_leaves_the_childs_own_device_and_key_alone()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString(), CanonicalCapabilityKey = Channel3 })]));

        Read(CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), child)).Should().BeEmpty();
    }

    [Fact]
    public void A_block_with_the_childs_own_device_and_key_is_nobodys_but_the_childs()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString(), CanonicalCapabilityKey = Channel3 })],
            Edge("in", "step", ("Unrelated", "Message"))));

        Read(CallerOf(Id(1), new { Unrelated = "hello" }), (Id(1), child)).Should().BeEmpty();
    }

    [Fact]
    public void Two_blocks_configuring_different_devices_both_resolve_the_one_literal_key()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("one", "SetDeviceState", new { DeviceId = Lamp.ToString() }), Node("two", "SetDeviceState", new { DeviceId = Other.ToString() })],
            Edge("in", "one", (Channel, "CanonicalCapabilityKey")), Edge("in", "two", (Channel, "CanonicalCapabilityKey"))));

        var references = ReadWith(TwoSwitches, CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), child));

        references.Select(reference => reference.DeviceId).Should().BeEquivalentTo([Lamp, Other]);
        references.Select(reference => reference.Reference).Distinct().Should().ContainSingle();
    }

    [Fact]
    public void A_literal_key_reaches_the_childs_device_through_the_pass_on_chain()
    {
        var references = Read(CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), HandsKey(Id(2))), (Id(2), ConfiguredDeviceKeyWired(Lamp)));

        references.Should().ContainSingle().Which.Reference.Should().Be($"node:call:input:Channel:{Channel3}");
    }

    [Fact]
    public void A_literal_key_and_a_literal_device_passed_together_name_the_device_and_the_key_under_the_devices_input()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = Other.ToString(), CanonicalCapabilityKey = "switch.channels[9].isOn" })],
            Edge("in", "step", ("Lamp", "DeviceId"), (Channel, "CanonicalCapabilityKey"))));

        var references = ReadWith(TwoSwitches, CallerOf(Id(1), new { Lamp = Lamp.ToString(), Channel = Channel3 }), (Id(1), child));

        references.Select(reference => reference.Reference).Should().BeEquivalentTo(["node:call:input:Lamp", $"node:call:input:Lamp:{Channel3}"]);
        references.Should().NotBeEmpty().And.OnlyContain(reference => reference.DeviceId == Lamp);
    }

    [Fact]
    public void A_literal_key_with_a_device_the_child_hands_down_as_its_own_literal_is_the_callers_reference()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Id(2).ToString(), Lamp = Lamp.ToString() })],
            Edge("in", "go", (Channel, Channel))));
        var grandchild = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState")],
            Edge("in", "step", ("Lamp", "DeviceId"), (Channel, "CanonicalCapabilityKey"))));

        var references = Read(CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), child), (Id(2), grandchild));

        references.Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.Reference == $"node:call:input:Channel:{Channel3}" && reference.DeviceId == Lamp && reference.ObjectId == CallerId);
    }

    [Fact]
    public void The_device_and_the_key_may_come_from_different_levels_of_one_pass_on_chain()
    {
        var middle = Json(Canvas0([Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Id(2).ToString(), Channel = Channel3 })],
            Edge("in", "go", ("Lamp", "Lamp"))));
        var grandchild = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState")],
            Edge("in", "step", ("Lamp", "DeviceId"), (Channel, "CanonicalCapabilityKey"))));

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString() }), (Id(1), middle), (Id(2), grandchild))
            .Should().Contain(reference => reference.CapabilityKey == Channel3 && reference.Reference == $"node:call:input:Lamp:{Channel3}");
    }

    [Fact]
    public void A_literal_key_at_the_engines_call_depth_is_reached_and_one_below_it_is_not()
    {
        var depth = WorkflowRunAdmission.MaxWorkflowCallDepth;
        (Guid, string)[] Through(int length)
        {
            var versions = new List<(Guid, string)>();
            for (var i = 1; i < length; i++) versions.Add((Id(i), HandsKey(Id(i + 1))));
            versions.Add((Id(length), ConfiguredDeviceKeyWired(Lamp)));
            return versions.ToArray();
        }

        Read(CallerOf(Id(1), new { Channel = Channel3 }), Through(depth)).Should().ContainSingle();
        Read(CallerOf(Id(1), new { Channel = Channel3 }), Through(depth + 1)).Should().BeEmpty();
    }

    [Fact]
    public void A_cycle_passing_a_literal_key_around_ends_and_still_reports_the_block()
    {
        var sets = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString() }), Node("go", "SubWorkflow", new { WorkflowId = Id(1).ToString() })],
            Edge("in", "step", (Channel, "CanonicalCapabilityKey")), Edge("in", "go", (Channel, Channel))));

        Read(CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), HandsKey(Id(2))), (Id(2), sets)).Should().ContainSingle();
    }

    [Fact]
    public void A_ladder_of_diamonds_passing_a_literal_key_is_walked_once_per_level()
    {
        const int levels = 10;
        var versions = new List<(Guid, string)>();
        for (var i = 1; i < levels; i++)
        {
            var calls = Enumerable.Range(0, 6).Select(n => $"c{n}").ToArray();
            versions.Add((Id(i), Json(Canvas0(
                [Node("in", "WorkflowInput"), .. calls.Select(call => CallNode(call, Id(i + 1), new { }))],
                calls.Select(call => Edge("in", call, (Channel, Channel))).ToArray()))));
        }
        versions.Add((Id(levels), ConfiguredDeviceKeyWired(Lamp)));

        var watch = Stopwatch.StartNew();
        Read(CallerOf(Id(1), new { Channel = Channel3 }), versions.ToArray()).Should().ContainSingle();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Literals_irrelevant_to_the_trace_do_not_multiply_the_walk()
    {
        const int levels = 10;
        var versions = new List<(Guid, string)>();
        for (var i = 1; i < levels; i++)
        {
            var calls = Enumerable.Range(0, 4).Select(n => $"c{n}").ToArray();
            versions.Add((Id(i), Json(Canvas0(
                [Node("in", "WorkflowInput"), .. calls.Select((call, n) => CallNode(call, Id(i + 1), new { Message = $"m{i}-{n}" }))],
                calls.Select(call => Edge("in", call, (Channel, Channel))).ToArray()))));
        }
        versions.Add((Id(levels), ConfiguredDeviceKeyWired(Lamp)));

        var watch = Stopwatch.StartNew();
        Read(CallerOf(Id(1), new { Channel = Channel3, Message = "start" }), versions.ToArray()).Should().ContainSingle();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_wired_value_wins_over_a_literal_the_child_configures_for_the_same_input()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Id(2).ToString(), Lamp = Other.ToString() })],
            Edge("in", "go", ("Lamp", "Lamp"), (Channel, Channel))));
        var grandchild = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState")],
            Edge("in", "step", ("Lamp", "DeviceId"), (Channel, "CanonicalCapabilityKey"))));

        var references = ReadWith(TwoSwitches, CallerOf(Id(1), new { Lamp = Lamp.ToString(), Channel = Channel3 }), (Id(1), child), (Id(2), grandchild));

        references.Should().NotBeEmpty().And.OnlyContain(reference => reference.DeviceId == Lamp);
    }

    [Fact]
    public void A_configured_literal_stays_when_nothing_is_wired_to_the_input()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Id(2).ToString(), Lamp = Other.ToString() })],
            Edge("in", "go", (Channel, Channel))));
        var grandchild = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState")],
            Edge("in", "step", ("Lamp", "DeviceId"), (Channel, "CanonicalCapabilityKey"))));

        var references = ReadWith(TwoSwitches, CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), child), (Id(2), grandchild));

        references.Should().ContainSingle().Which.DeviceId.Should().Be(Other);
    }

    [Fact]
    public void A_call_that_passes_no_literal_is_not_walked()
    {
        SubWorkflowArgumentReferences.PassesLiterals(View(CallerId, CallerOf(Id(1), new { }))).Should().BeFalse();
        SubWorkflowArgumentReferences.PassesLiterals(View(CallerId, CallerOf(Id(1), new { Channel = Channel3 }))).Should().BeTrue();
    }

    [Fact]
    public void The_devices_a_walk_can_meet_are_the_ones_configured_or_passed_as_literals()
    {
        var camera = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var nested = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var caller = Json(Canvas0([CallNode("one", Id(1), new { A = Lamp.ToString(), B = "text" })]));
        var child = Json(Canvas0([
            Node("camera", "GetCameraMediaUrl", new { Device = camera.ToString() }),
            Node("box", "IfElse", sub: new() { ["Then"] = Canvas0([Node("inner", "GetDeviceBoolProperty", new { Device = nested.ToString() })]) }),
            Node("plain", "SetDeviceState", new { DeviceId = Other.ToString() })]));

        SubWorkflowArgumentReferences.DevicesOf([View(CallerId, caller), View(Id(1), child)]).Should().BeEquivalentTo([Lamp, camera, nested, Other]);
    }

    [Fact]
    public void An_empty_literal_key_leaves_the_childs_own_device_and_key_alone()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString(), CanonicalCapabilityKey = Channel3 })],
            Edge("in", "step", (Channel, "CanonicalCapabilityKey"))));

        Read(CallerOf(Id(1), new { Channel = " " }), (Id(1), child)).Should().BeEmpty();
    }

    [Fact]
    public void A_blank_key_wired_to_a_block_replaces_the_key_the_block_configures_as_the_engine_runs_it()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = Channel3 })],
            Edge("in", "step", ("Lamp", "DeviceId"), (Channel, "CanonicalCapabilityKey"))));

        Read(CallerOf(Id(1), new { Lamp = Lamp.ToString(), Channel = " " }), (Id(1), child))
            .Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Device);
    }

    [Fact]
    public void Every_literal_a_call_hands_its_child_is_followed_not_only_the_first()
    {
        var grandchild = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("a", "SetDeviceState"), Node("b", "SetDeviceState")],
            Edge("in", "a", ("A", "DeviceId"), (Channel, "CanonicalCapabilityKey")), Edge("in", "b", ("B", "DeviceId"), (Channel, "CanonicalCapabilityKey"))));
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Id(2).ToString(), A = Lamp.ToString(), B = Other.ToString() })],
            Edge("in", "go", (Channel, Channel))));

        ReadWith(TwoSwitches, CallerOf(Id(1), new { Channel = Channel3 }), (Id(1), child), (Id(2), grandchild))
            .Select(reference => reference.DeviceId).Should().BeEquivalentTo([Lamp, Other]);
    }

    [Fact]
    public void One_device_text_reaching_a_workflow_from_two_different_caller_inputs_is_a_reference_of_each()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("first", "SubWorkflow", new { WorkflowId = Id(2).ToString() }), Node("second", "SubWorkflow", new { WorkflowId = Id(2).ToString() })],
            Edge("in", "first", ("P1", "Lamp")), Edge("in", "second", ("P2", "Lamp"))));

        var references = Read(CallerOf(Id(1), new { P1 = Lamp.ToString(), P2 = Lamp.ToString() }), (Id(1), child), (Id(2), SetsChannel3()));

        references.Select(reference => reference.Reference).Should().BeEquivalentTo(
            ["node:call:input:P1", $"node:call:input:P1:{Channel3}", "node:call:input:P2", $"node:call:input:P2:{Channel3}"]);
    }

    [Fact]
    public void One_device_text_reaching_a_workflow_under_two_different_input_names_reaches_the_block_of_each()
    {
        var grandchild = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("a", "SetDeviceState", new { CanonicalCapabilityKey = Channel3 }),
             Node("b", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "switch.channels[1].isOn" })],
            Edge("in", "a", ("A", "DeviceId")), Edge("in", "b", ("B", "Device"))));
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("first", "SubWorkflow", new { WorkflowId = Id(2).ToString() }), Node("second", "SubWorkflow", new { WorkflowId = Id(2).ToString() })],
            Edge("in", "first", ("P", "A")), Edge("in", "second", ("P", "B"))));

        Read(CallerOf(Id(1), new { P = Lamp.ToString() }), (Id(1), child), (Id(2), grandchild)).Select(reference => reference.CapabilityKey).Where(key => key != null)
            .Should().BeEquivalentTo([Channel3, "switch.channels[1].isOn"]);
    }

    private static string PassesTarget(Guid child, string key, Guid? device = null) => Json(new
    {
        nodes = new[] { Node("__workflow_input__", "WorkflowInput"), Node("call", "SubWorkflow", new { WorkflowId = child.ToString() }) },
        edges = new object[]
        {
            new
            {
                id = "e", sourceNodeId = "__workflow_input__", targetNodeId = "call",
                mappings = new Dictionary<string, object>
                {
                    ["Light"] = new { type = "literal", literalValue = new { deviceId = (device ?? Lamp).ToString("D"), key } },
                },
            },
        },
    });

    private static string HandsTargetTo(string block) => Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("step", block)], Edge("in", "step", ("Light", "Target"))));

    [Theory]
    [InlineData("SetProperty", DeviceReferenceKind.Write)]
    [InlineData("GetProperty", DeviceReferenceKind.StateRead)]
    [InlineData("WaitForProperty", DeviceReferenceKind.StateRead)]
    public void A_literal_target_is_the_calling_nodes_reference_written_when_the_child_writes_it(string block, DeviceReferenceKind kind)
    {
        var references = Read(PassesTarget(Id(1), Channel3), (Id(1), HandsTargetTo(block)));

        references.Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.ObjectType == "workflow" && reference.ObjectId == CallerId && reference.Reference == $"node:call:input:Light:{Channel3}"
            && reference.DeviceId == Lamp && reference.CapabilityKey == Channel3 && reference.Kind == kind);
    }

    [Fact]
    public void A_literal_target_on_a_channel_the_device_lost_raises_channel_missing_on_the_caller()
    {
        var references = Read(PassesTarget(Id(1), Channel3), (Id(1), HandsTargetTo("SetProperty")));

        var evaluation = Evaluate(references, null, new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(1, "one", "One", Controllable: true)],
            }]));

        var finding = evaluation.Findings.Should().ContainSingle().Subject;
        finding.Code.Should().Be("device.channel.missing");
        finding.Reference.ObjectId.Should().Be(CallerId);
        finding.Reference.Reference.Should().Be($"node:call:input:Light:{Channel3}");
    }

    [Fact]
    public void A_literal_target_is_a_read_reference_though_the_child_has_no_current_version()
    {
        Read(PassesTarget(Id(1), Channel3)).Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.StateRead);
    }

    [Theory]
    [InlineData("switch.unknown")]
    [InlineData("light.isOn")]
    public void A_literal_target_whose_key_is_not_its_devices_is_the_device_alone(string key)
    {
        Read(PassesTarget(Id(1), key), (Id(1), HandsTargetTo("SetProperty"))).Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.Reference == "node:call:input:Light" && reference.Kind == DeviceReferenceKind.Device && reference.CapabilityKey == null);
    }

    [Fact]
    public void A_literal_target_handed_on_by_the_child_is_written_by_the_grandchild_for_the_caller()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Id(2).ToString() })], Edge("in", "go", ("Light", "Light"))));

        Read(PassesTarget(Id(1), Channel3), (Id(1), child), (Id(2), HandsTargetTo("SetProperty"))).Should().ContainSingle()
            .Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    [Fact]
    public void A_childs_own_literal_target_is_not_the_callers()
    {
        var child = Json(new
        {
            nodes = new[] { Node("__workflow_input__", "WorkflowInput"), Node("step", "SetProperty") },
            edges = new object[]
            {
                new { id = "e", sourceNodeId = "__workflow_input__", targetNodeId = "step", mappings = new Dictionary<string, object>
                {
                    ["Target"] = new { type = "literal", literalValue = new { deviceId = Lamp.ToString("D"), key = Channel3 } },
                } },
            },
        });

        Read(CallerOf(Id(1), new { Note = "x" }), (Id(1), child)).Should().BeEmpty();
        View(Id(1), child).Devices().Should().Equal(Lamp);
    }

    private static string PassesTargetToAWiredWorkflow(string key) => Json(new
    {
        nodes = new[] { Node("__workflow_input__", "WorkflowInput"), Node("call", "SubWorkflow") },
        edges = new object[]
        {
            new
            {
                id = "e", sourceNodeId = "__workflow_input__", targetNodeId = "call",
                mappings = new Dictionary<string, object>
                {
                    ["WorkflowId"] = new { type = "direct", sourceOutputName = "Child" },
                    ["Light"] = new { type = "literal", literalValue = new { deviceId = Lamp.ToString("D"), key } },
                },
            },
        },
    });

    [Fact]
    public void A_literal_target_on_a_call_whose_workflow_is_wired_is_the_calling_nodes_read_reference()
    {
        var json = PassesTargetToAWiredWorkflow(Channel3);

        WorkflowReferenceDefinitionReader.Read(CallerId, json).Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.ObjectId == CallerId && reference.Reference == $"node:call:input:Light:{Channel3}"
            && reference.DeviceId == Lamp && reference.CapabilityKey == Channel3 && reference.Kind == DeviceReferenceKind.StateRead);
        SubWorkflowArgumentReferences.Read(View(CallerId, json), Views(), Types).Should().BeEmpty();
    }

    [Fact]
    public void A_literal_target_on_a_call_whose_workflow_is_wired_raises_channel_missing_on_the_caller()
    {
        var references = WorkflowReferenceDefinitionReader.Read(CallerId, PassesTargetToAWiredWorkflow(Channel3));

        var evaluation = Evaluate(references, null, new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(1, "one", "One", Controllable: true)],
            }]));

        evaluation.Findings.Should().ContainSingle().Which.Code.Should().Be("device.channel.missing");
    }

    [Fact]
    public void A_static_calls_literal_target_is_read_against_its_child_and_not_by_the_definition_reader()
    {
        WorkflowReferenceDefinitionReader.Read(CallerId, PassesTarget(Id(1), Channel3)).Should().BeEmpty();
    }

    [Fact]
    public void A_caller_passing_a_literal_target_passes_literals_and_names_its_device()
    {
        var other = Guid.NewGuid();
        var view = View(CallerId, PassesTarget(Id(1), Channel3, other));

        SubWorkflowArgumentReferences.PassesLiterals(view).Should().BeTrue();
        view.Devices().Should().Equal(other);
    }
}
