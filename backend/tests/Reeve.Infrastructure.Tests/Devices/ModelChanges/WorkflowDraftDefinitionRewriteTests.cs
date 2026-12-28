using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class WorkflowDraftDefinitionRewriteTests
{
    private static readonly Guid Old = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid New = Guid.Parse("00000000-0000-0000-0000-0000000000a0");

    private static CollapsePlan Plan(bool retire = true) =>
        new(New, "outlet.channels", [new CollapseDevicePlan(Old, [], retire, retire ? [new CollapseChannelMapping(null, 2)] : [])], []);

    private static string Definition(string nodes, string edges = "") => $$"""{"nodes":[{{nodes}}],"edges":[{{edges}}]}""";

    private static string Edge(string target, string input) =>
        $$$$"""{"id":"e-{{{{target}}}}-{{{{input}}}}","sourceNodeId":"start","targetNodeId":"{{{{target}}}}","mappings":{"{{{{input}}}}":{"type":"direct","sourceOutputName":"value"}}}""";

    private static string Node(string id, string block, string configuration, string? sub = null) =>
        $$"""{"id":"{{id}}","blockTypeId":"{{block}}","position":{"x":0,"y":0},"configuration":{{configuration}}{{(sub is null ? "" : $",\"subCanvases\":{{\"Body\":{sub}}}")}}}""";

    private static JsonObject ConfigOf(string json, int index = 0) =>
        JsonNode.Parse(json)!["nodes"]![index]!["configuration"]!.AsObject();

    [Theory]
    [InlineData("SetDeviceState", "DeviceId")]
    [InlineData("GetDeviceBoolProperty", "Device")]
    [InlineData("GetDeviceNumberProperty", "Device")]
    public void A_block_with_a_device_and_a_key_moves_both_together(string block, string devicePort)
    {
        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(
            Definition(Node("n1", block, $$"""{"{{devicePort}}":"{{Old}}","CanonicalCapabilityKey":"outlet.isOn","Value":true}""")), Plan());

        var config = ConfigOf(rewritten!);
        config[devicePort]!.GetValue<string>().Should().Be(New.ToString());
        config["CanonicalCapabilityKey"]!.GetValue<string>().Should().Be("outlet.channels[2].isOn");
        config["Value"]!.GetValue<bool>().Should().BeTrue("the rest of the configuration survives");
    }

    [Fact]
    public void A_block_whose_key_has_no_counterpart_stays_entirely_on_the_old_device()
    {
        WorkflowDraftDefinitionRewrite.Rewrite(
            Definition(Node("n1", "GetDeviceNumberProperty", $$"""{"Device":"{{Old}}","CanonicalCapabilityKey":"outlet.power.power"}""")), Plan())
            .Should().BeNull();
    }

    [Theory]
    [InlineData("SetDeviceState", "DeviceId")]
    [InlineData("GetDeviceBoolProperty", "Device")]
    public void A_keyed_block_whose_key_is_not_a_literal_stays_entirely_on_the_old_device(string block, string devicePort)
    {
        WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("n1", block, $$"""{"{{devicePort}}":"{{Old}}"}""")), Plan()).Should().BeNull(
            "the key it will use is wired from elsewhere, and moving only the device would address the wrong capability");
        WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("n1", block, $$"""{"{{devicePort}}":"{{Old}}","CanonicalCapabilityKey":""}""")), Plan())
            .Should().BeNull("an empty key is no key");
    }

    [Theory]
    [InlineData("CanonicalCapabilityKey")]
    [InlineData("DeviceId")]
    public void A_block_with_a_wired_device_or_key_port_stays_whole_because_the_configured_value_is_not_the_one_used(string wiredPort)
    {
        WorkflowDraftDefinitionRewrite.Rewrite(
            Definition(Node("n1", "SetDeviceState", $$"""{"DeviceId":"{{Old}}","CanonicalCapabilityKey":"outlet.isOn"}"""), Edge("n1", wiredPort)), Plan())
            .Should().BeNull();
    }

    [Fact]
    public void A_wire_into_another_port_of_the_block_does_not_hold_it_back()
    {
        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(Definition(
            Node("n1", "SetDeviceState", $$"""{"DeviceId":"{{Old}}","CanonicalCapabilityKey":"outlet.isOn"}"""), Edge("n1", "Value")), Plan());

        ConfigOf(rewritten!)["DeviceId"]!.GetValue<string>().Should().Be(New.ToString());
    }

    [Fact]
    public void A_block_keeps_its_name_on_every_canvas_when_its_device_is_moved()
    {
        var configuration = $$"""{"DeviceId":"{{Old}}","CanonicalCapabilityKey":"outlet.isOn"}""";
        static string Named(string node, string name) => node.Insert(1, $"\"displayName\":\"{name}\",");
        var inner = Definition(Named(Node("inner", "SetDeviceState", configuration), "Hall lamp"));

        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(
            Definition(Named(Node("outer", "SetDeviceState", configuration, inner), "Porch lamp")), Plan());

        var outer = JsonNode.Parse(rewritten!)!["nodes"]![0]!;
        var nested = outer["subCanvases"]!["Body"]!["nodes"]![0]!;
        nested["configuration"]!["DeviceId"]!.GetValue<string>().Should().Be(New.ToString());
        outer["displayName"]!.GetValue<string>().Should().Be("Porch lamp");
        nested["displayName"]!.GetValue<string>().Should().Be("Hall lamp");
    }

    [Theory]
    [InlineData("GetCameraMediaUrl")]
    [InlineData("SendCameraNotification")]
    public void A_camera_block_moves_by_its_device_alone(string block)
    {
        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("n1", block, $$"""{"Device":"{{Old}}","EventId":"e1"}""")), Plan());

        ConfigOf(rewritten!)["Device"]!.GetValue<string>().Should().Be(New.ToString());
    }

    [Theory]
    [InlineData("GetCameraMediaUrl")]
    [InlineData("SendCameraNotification")]
    public void A_camera_block_moves_only_for_a_device_the_collapse_carries(string block)
    {
        WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("n1", block, $$"""{"Device":"{{Other}}"}""")), Plan()).Should().BeNull();
        WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("n1", block, $$"""{"Device":"{{Old}}"}""")), Plan(retire: false)).Should().BeNull();
    }

    [Fact]
    public void A_hue_block_moves_to_the_light_its_own_is_merged_into()
    {
        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("n1", "AdjustHue", $$"""{"Light":"{{Old}}","Delta":30}""")),
            new MergeReferenceMap(Old, New));

        ConfigOf(rewritten!)["Light"]!.GetValue<string>().Should().Be(New.ToString());
    }

    [Fact]
    public void A_block_inside_a_branch_moves_with_the_rest()
    {
        var inner = Definition(Node("inner", "SetDeviceState", $$"""{"DeviceId":"{{Old}}","CanonicalCapabilityKey":"outlet.isOn"}"""));
        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("loop", "IterateOver", "{}", inner)), Plan());

        var innerConfig = JsonNode.Parse(rewritten!)!["nodes"]![0]!["subCanvases"]!["Body"]!["nodes"]![0]!["configuration"]!;
        innerConfig["DeviceId"]!.GetValue<string>().Should().Be(New.ToString());
    }

    [Fact]
    public void Blocks_on_other_devices_wired_ports_and_other_block_types_are_left_alone()
    {
        WorkflowDraftDefinitionRewrite.Rewrite(Definition(
            Node("a", "SetDeviceState", $$"""{"DeviceId":"{{Other}}","CanonicalCapabilityKey":"outlet.isOn"}""") + ","
            + Node("b", "SetDeviceState", """{"CanonicalCapabilityKey":"outlet.isOn"}""") + ","
            + Node("c", "SendNotification", $$"""{"Device":"{{Old}}"}""")), Plan()).Should().BeNull();
    }

    [Fact]
    public void A_device_the_collapse_does_not_carry_is_left_alone()
    {
        WorkflowDraftDefinitionRewrite.Rewrite(
            Definition(Node("a", "SetDeviceState", $$"""{"DeviceId":"{{Old}}","CanonicalCapabilityKey":"outlet.isOn"}""")), Plan(retire: false))
            .Should().BeNull();
    }

    [Fact]
    public void An_unreadable_definition_moves_nothing()
    {
        WorkflowDraftDefinitionRewrite.Rewrite("not json", Plan()).Should().BeNull();
    }

    private static ChannelRenumberReferenceMap Renumber(params int[] declared) => new(Old,
        new Dictionary<ChannelRenumberKey, int?> { [new ChannelRenumberKey("outlet.channels", 3)] = 4 },
        [new CapabilityAvailabilityDescriptor(Reeve.Contracts.Devices.Canonical.DeviceType.Outlet,
        [
            new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = declared.Select(number => new ChannelDeclaration(number, null, $"Ch {number}")).ToArray(),
            },
        ])]);

    [Fact]
    public void A_renumber_moves_the_key_and_keeps_the_device_and_the_rest_of_the_block()
    {
        var changes = new List<(string OldReference, string NewReference)>();
        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(Definition(
            Node("set", "SetDeviceState", $$"""{"DeviceId":"{{Old}}","CanonicalCapabilityKey":"outlet.channels[3].isOn","Value":true}""") + ","
            + Node("keep", "GetDeviceBoolProperty", $$"""{"Device":"{{Old}}","CanonicalCapabilityKey":"outlet.channels[1].isOn"}""") + ","
            + Node("cam", "SendCameraNotification", $$"""{"Device":"{{Old}}"}""")), Renumber(1, 4), changes);

        var moved = ConfigOf(rewritten!);
        moved["DeviceId"]!.GetValue<string>().Should().Be(Old.ToString());
        moved["CanonicalCapabilityKey"]!.GetValue<string>().Should().Be("outlet.channels[4].isOn");
        moved["Value"]!.GetValue<bool>().Should().BeTrue();
        ConfigOf(rewritten!, 1)["CanonicalCapabilityKey"]!.GetValue<string>().Should().Be("outlet.channels[1].isOn");
        ConfigOf(rewritten!, 2)["Device"]!.GetValue<string>().Should().Be(Old.ToString());
        changes.Should().ContainSingle().Which.Should().Match<(string OldReference, string NewReference)>(change =>
            change.OldReference.Contains("outlet.channels[3].isOn") && change.NewReference.Contains("outlet.channels[4].isOn"));
    }

    [Fact]
    public void A_renumber_moves_the_key_of_a_device_property_block()
    {
        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(Definition(
            Node("get", "GetDeviceBoolProperty", $$"""{"Device":"{{Old}}","CanonicalCapabilityKey":"outlet.channels[3].isOn"}""")), Renumber(1, 4));

        var config = ConfigOf(rewritten!);
        config["CanonicalCapabilityKey"]!.GetValue<string>().Should().Be("outlet.channels[4].isOn");
        config["Device"]!.GetValue<string>().Should().Be(Old.ToString());
    }

    [Fact]
    public void A_renumber_reaches_a_block_in_a_branch_and_names_it_by_its_canvas_path()
    {
        var inner = Definition(Node("inner", "SetDeviceState", $$"""{"DeviceId":"{{Old}}","CanonicalCapabilityKey":"outlet.channels[3].isOn"}"""));
        var changes = new List<(string OldReference, string NewReference)>();

        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("loop", "IterateOver", "{}", inner)), Renumber(1, 4), changes);

        JsonNode.Parse(rewritten!)!["nodes"]![0]!["subCanvases"]!["Body"]!["nodes"]![0]!["configuration"]!["CanonicalCapabilityKey"]!
            .GetValue<string>().Should().Be("outlet.channels[4].isOn");
        changes.Should().ContainSingle().Which.OldReference.Should().Contain("inner").And.Contain("loop");
    }

    [Fact]
    public void A_renumber_leaves_another_device_and_a_wired_key_alone()
    {
        WorkflowDraftDefinitionRewrite.Rewrite(Definition(
            Node("a", "SetDeviceState", $$"""{"DeviceId":"{{Other}}","CanonicalCapabilityKey":"outlet.channels[3].isOn"}""") + ","
            + Node("b", "SetDeviceState", $$"""{"DeviceId":"{{Old}}","CanonicalCapabilityKey":"outlet.channels[3].isOn"}"""),
            Edge("b", "CanonicalCapabilityKey")), Renumber(1, 4)).Should().BeNull();
    }

    [Fact]
    public void Rewriting_the_result_again_moves_nothing()
    {
        var once = WorkflowDraftDefinitionRewrite.Rewrite(Definition(
            Node("set", "SetDeviceState", $$"""{"DeviceId":"{{Old}}","CanonicalCapabilityKey":"outlet.channels[3].isOn"}""")), Renumber(1, 4));

        WorkflowDraftDefinitionRewrite.Rewrite(once!, Renumber(1, 4)).Should().BeNull();
    }

    private static string LiteralEdge(string target, Guid device, string key, string input = "Target", string more = "") =>
        "{\"id\":\"lit-" + target + "\",\"sourceNodeId\":\"__workflow_input__\",\"targetNodeId\":\"" + target + "\",\"mappings\":{\""
        + input + "\":{\"type\":\"literal\",\"literalValue\":{\"deviceId\":\"" + device.ToString("D") + "\",\"key\":\"" + key + "\"}}" + more + "}}";

    private static JsonObject MappingsOf(string json, int edge = 0) =>
        JsonNode.Parse(json)!["edges"]![edge]!["mappings"]!.AsObject();

    private static (string DeviceId, string Key) TargetIn(JsonObject mappings, string input = "Target") =>
        (mappings[input]!["literalValue"]!["deviceId"]!.GetValue<string>(), mappings[input]!["literalValue"]!["key"]!.GetValue<string>());

    [Theory]
    [InlineData("SetProperty")]
    [InlineData("GetProperty")]
    [InlineData("WaitForProperty")]
    public void A_collapse_moves_a_property_blocks_literal_target_as_one_value(string block)
    {
        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("n1", block, "{}"),
            LiteralEdge("n1", Old, "outlet.isOn", more: ",\"Value\":{\"type\":\"literal\",\"literalValue\":true}")), Plan());

        var mappings = MappingsOf(rewritten!);
        TargetIn(mappings).Should().Be((New.ToString("D"), "outlet.channels[2].isOn"));
        mappings["Value"]!["literalValue"]!.GetValue<bool>().Should().BeTrue("the node's other literals survive");
    }

    [Fact]
    public void A_renumber_moves_a_literal_targets_channel_and_records_the_key_change()
    {
        var changes = new List<(string OldReference, string NewReference)>();
        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("set", "SetProperty", "{}"),
            LiteralEdge("set", Old, "outlet.channels[3].isOn")), Renumber(1, 4), changes);

        TargetIn(MappingsOf(rewritten!)).Should().Be((Old.ToString("D"), "outlet.channels[4].isOn"));
        changes.Should().Equal(("node:set:outlet.channels[3].isOn", "node:set:outlet.channels[4].isOn"));
    }

    [Fact]
    public void A_sub_workflow_literal_target_argument_moves_and_names_its_input()
    {
        var changes = new List<(string OldReference, string NewReference)>();
        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(Definition(
            Node("call", "SubWorkflow", $$"""{"WorkflowId":"{{Other}}"}"""), LiteralEdge("call", Old, "outlet.channels[3].isOn", "Light")), Renumber(1, 4), changes);

        TargetIn(MappingsOf(rewritten!), "Light").Should().Be((Old.ToString("D"), "outlet.channels[4].isOn"));
        changes.Should().Equal(("node:call:input:Light:outlet.channels[3].isOn", "node:call:input:Light:outlet.channels[4].isOn"));
    }

    [Fact]
    public void A_literal_target_in_a_branch_moves_and_is_named_by_its_canvas_path()
    {
        var inner = Definition(Node("inner", "GetProperty", "{}"), LiteralEdge("inner", Old, "outlet.channels[3].isOn"));
        var changes = new List<(string OldReference, string NewReference)>();

        var rewritten = WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("loop", "IterateOver", "{}", inner)), Renumber(1, 4), changes);

        JsonNode.Parse(rewritten!)!["nodes"]![0]!["subCanvases"]!["Body"]!["edges"]![0]!["mappings"]!["Target"]!["literalValue"]!["key"]!
            .GetValue<string>().Should().Be("outlet.channels[4].isOn");
        changes.Should().ContainSingle().Which.OldReference.Should().Be("node:inner:outlet.channels[3].isOn#loop>Body");
    }

    [Fact]
    public void A_literal_target_whose_key_has_no_counterpart_or_on_another_device_stays()
    {
        WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("n1", "GetProperty", "{}"), LiteralEdge("n1", Old, "outlet.power.power")), Plan())
            .Should().BeNull();
        WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("n1", "SetProperty", "{}"), LiteralEdge("n1", Other, "outlet.channels[3].isOn")), Renumber(1, 4))
            .Should().BeNull();
    }

    [Fact]
    public void A_literal_target_with_a_wire_on_the_same_port_stays()
    {
        WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("n1", "SetProperty", "{}"),
            LiteralEdge("n1", Old, "outlet.channels[3].isOn") + "," + Edge("n1", "Target")), Renumber(1, 4)).Should().BeNull();
    }

    [Fact]
    public void Rewriting_a_moved_literal_target_again_moves_nothing()
    {
        var once = WorkflowDraftDefinitionRewrite.Rewrite(Definition(Node("set", "SetProperty", "{}"),
            LiteralEdge("set", Old, "outlet.channels[3].isOn")), Renumber(1, 4));

        WorkflowDraftDefinitionRewrite.Rewrite(once!, Renumber(1, 4)).Should().BeNull();
    }
}
