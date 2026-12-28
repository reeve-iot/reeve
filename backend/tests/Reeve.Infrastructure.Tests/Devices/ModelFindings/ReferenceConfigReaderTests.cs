using AwesomeAssertions;
using System.Text.Json;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class TriggerReferenceConfigReaderTests
{
    [Theory]
    [InlineData("\"buttonIndex\":\"7\"", 7)]
    [InlineData("\"buttonIndex\":7", 7)]
    public void Reads_button_index_from_text_or_number(string buttonProperty, int expected)
    {
        var result = TriggerReferenceConfigReader.Read("{\"deviceId\":\"11111111-1111-1111-1111-111111111111\",\"canonicalCapabilityKey\":\"switch.isOn\"," + buttonProperty + "}");

        result.DeviceId.Should().Be(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        result.CapabilityKey.Should().Be("switch.isOn");
        result.ButtonIndex.Should().Be(expected);
    }

    [Fact]
    public void An_invalid_optional_string_does_not_hide_the_device_reference()
    {
        var result = TriggerReferenceConfigReader.Read("{\"deviceId\":\"11111111-1111-1111-1111-111111111111\",\"canonicalCapabilityKey\":\"\\uD800\"}");

        result.DeviceId.Should().Be(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        result.CapabilityKey.Should().BeNull();
    }

    [Fact]
    public void A_sibling_key_with_a_lone_surrogate_gives_an_empty_config_instead_of_throwing()
    {
        var json = """
        {"deviceId":"11111111-1111-1111-1111-111111111111","canonicalCapabilityKey":"switch.isOn","\uD800_a_sibling_key_that_cannot_be_read":1}
        """;

        var result = TriggerReferenceConfigReader.Read(json);

        result.Should().Be(new TriggerReferenceConfig(null, null, null));
    }
}

public sealed class TriggerDeviceReferenceTests
{
    [Fact]
    public void Returns_null_when_a_sibling_key_has_a_lone_surrogate()
    {
        var deviceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        TriggerDeviceReference.Read("{\"deviceId\":\"" + deviceId + "\",\"\\uD800xxx\":1}")
            .Should().BeNull();
    }
}

public sealed class WorkflowReferenceDefinitionReaderTests
{
    [Fact]
    public void Finds_targets_in_root_and_nested_canvases_and_skips_dynamic_device_ports()
    {
        var deviceId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var json = """
        {"nodes":[
          {"id":"read", "blockTypeId":"GetDeviceBoolProperty", "configuration":{"Device":"DEVICE_ID","CanonicalCapabilityKey":"light.isOn"}},
          {"id":"dynamic", "blockTypeId":"GetDeviceBoolProperty", "configuration":{"CanonicalCapabilityKey":"light.isOn"}},
          {"id":"loop", "blockTypeId":"ForEach", "subCanvases":{"body":{"nodes":[
            {"id":"write", "blockTypeId":"SetDeviceState", "configuration":{"DeviceId":"DEVICE_ID","CanonicalCapabilityKey":"light.isOn"}}
          ],"edges":[]}}}
        ],"edges":[]}
        """.Replace("DEVICE_ID", deviceId.ToString(), StringComparison.Ordinal);

        var result = WorkflowReferenceDefinitionReader.Read(workflowId, json);

        result.Should().HaveCount(2);
        result.Should().NotBeEmpty().And.OnlyContain(reference => reference.DeviceId == deviceId && reference.ObjectId == workflowId);
        result.Select(reference => reference.Kind == DeviceReferenceKind.Write).Should().BeEquivalentTo([false, true]);
    }

    [Fact]
    public void An_invalid_key_keeps_the_device_reference_and_its_valid_sibling()
    {
        var deviceId = Guid.NewGuid();
        var json = "{\"nodes\":[{\"id\":\"bad-key\",\"blockTypeId\":\"GetDeviceBoolProperty\",\"configuration\":{\"Device\":\"" + deviceId + "\",\"CanonicalCapabilityKey\":\"\\uD800\"}},{\"id\":\"good\",\"blockTypeId\":\"GetCameraMediaUrl\",\"configuration\":{\"Device\":\"" + deviceId + "\"}}],\"edges\":[]}";

        WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json).Should().HaveCount(2)
            .And.OnlyContain(reference => reference.DeviceId == deviceId);
    }

    [Fact]
    public void An_unreadable_kind_keeps_the_write_reference_with_no_stored_value() =>
        AssertWriteKeptWithoutValue("""Enum\uD800 a stored kind that cannot be read""", "cool");

    [Fact]
    public void An_unreadable_value_keeps_the_write_reference_with_no_stored_value() =>
        AssertWriteKeptWithoutValue("Enum", """cool\uD800 a stored value that cannot be read""");

    private static void AssertWriteKeptWithoutValue(string kind, string value)
    {
        var deviceId = Guid.NewGuid();
        var json = """{"nodes":[{"id":"set","blockTypeId":"SetDeviceState","configuration":{"DeviceId":"DEVICE_ID","CanonicalCapabilityKey":"climate.mode","Kind":"KIND","Value":"VALUE"}}],"edges":[]}"""
            .Replace("DEVICE_ID", deviceId.ToString(), StringComparison.Ordinal)
            .Replace("KIND", kind, StringComparison.Ordinal)
            .Replace("VALUE", value, StringComparison.Ordinal);

        var result = WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json);

        result.Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.DeviceId == deviceId && reference.Kind == DeviceReferenceKind.Write
            && reference.CapabilityKey == "climate.mode" && reference.StoredValue == null);
    }

    [Theory]
    [InlineData("GetCameraMediaUrl")]
    [InlineData("SendCameraNotification")]
    [InlineData("getcameramediaurl")]
    public void A_camera_block_with_a_literal_device_gives_a_device_only_reference(string block)
    {
        var deviceId = Guid.NewGuid();
        var json = "{\"nodes\":[{\"id\":\"cam\",\"blockTypeId\":\"" + block + "\",\"configuration\":{\"Device\":\"" + deviceId + "\"}}],\"edges\":[]}";

        var result = WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json);

        result.Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.DeviceId == deviceId && reference.Kind == DeviceReferenceKind.Device && reference.CapabilityKey == null);
    }

    [Fact]
    public void A_camera_block_on_a_retired_device_raises_device_replaced_and_nothing_else()
    {
        var deviceId = Guid.NewGuid();
        var json = "{\"nodes\":[{\"id\":\"cam\",\"blockTypeId\":\"SendCameraNotification\",\"configuration\":{\"Device\":\"" + deviceId + "\",\"CanonicalCapabilityKey\":\"light.isOn\"}}],\"edges\":[]}";
        var references = WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json);
        var input = new DeviceModelScanInput([], new Dictionary<ChannelRenumberKey, int?>(), new DeviceRetirement(true));

        var evaluation = DeviceModelRevalidator.EvaluateReferences(input, references, RevalidationMode.Structural, ScanScope.Complete);

        evaluation.Findings.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
    }

    [Fact]
    public void A_camera_block_on_a_device_that_is_not_retired_raises_no_finding()
    {
        var deviceId = Guid.NewGuid();
        var json = "{\"nodes\":[{\"id\":\"cam\",\"blockTypeId\":\"SendCameraNotification\",\"configuration\":{\"Device\":\"" + deviceId + "\",\"CanonicalCapabilityKey\":\"light.isOn\"}}],\"edges\":[]}";
        var references = WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json);
        var input = new DeviceModelScanInput([], new Dictionary<ChannelRenumberKey, int?>(), null);

        references.Should().ContainSingle();
        DeviceModelRevalidator.EvaluateReferences(input, references, RevalidationMode.Structural, ScanScope.Complete)
            .Findings.Should().BeEmpty();
    }

    [Fact]
    public void A_camera_block_with_a_wired_or_expression_device_gives_nothing()
    {
        var json = """
        {"nodes":[
          {"id":"wired", "blockTypeId":"GetCameraMediaUrl", "configuration":{"EventId":"e1"}},
          {"id":"expr", "blockTypeId":"SendCameraNotification", "configuration":{"Device":"expr:${trigger.deviceId}"}}
        ],"edges":[{"sourceNodeId":"a","sourcePort":"x","targetNodeId":"wired","targetPort":"Device"}]}
        """;

        WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json).Should().BeEmpty();
    }

    [Fact]
    public void A_camera_block_in_a_sub_canvas_keeps_its_canvas_path()
    {
        var deviceId = Guid.NewGuid();
        var json = """
        {"nodes":[
          {"id":"cam", "blockTypeId":"GetCameraMediaUrl", "configuration":{"Device":"DEVICE_ID"}},
          {"id":"box", "blockTypeId":"If", "subCanvases":{"then":{"nodes":[
            {"id":"cam", "blockTypeId":"GetCameraMediaUrl", "configuration":{"Device":"DEVICE_ID"}}
          ],"edges":[]}}}
        ],"edges":[]}
        """.Replace("DEVICE_ID", deviceId.ToString(), StringComparison.Ordinal);

        var result = WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json);

        result.Should().HaveCount(2);
        result.Select(reference => reference.Reference).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public void A_device_port_wired_from_another_block_does_not_read_the_configured_device()
    {
        var configuredDeviceId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var json = """
        {"nodes":[
          {"id":"producer", "blockTypeId":"GetDeviceBoolProperty", "configuration":{"Device":"11111111-1111-1111-1111-111111111111"}},
          {"id":"consumer", "blockTypeId":"SetDeviceState", "configuration":{"DeviceId":"CONFIGURED_DEVICE_ID","CanonicalCapabilityKey":"light.isOn"}}
        ],"edges":[
          {"id":"e1","sourceNodeId":"producer","targetNodeId":"consumer","mappings":{"DeviceId":{"type":"direct","sourceOutputName":"Value"}}}
        ]}
        """.Replace("CONFIGURED_DEVICE_ID", configuredDeviceId.ToString(), StringComparison.Ordinal);

        var result = WorkflowReferenceDefinitionReader.Read(workflowId, json);

        result.Should().HaveCount(1);
        result.Should().NotBeEmpty().And.OnlyContain(r => r.DeviceId == Guid.Parse("11111111-1111-1111-1111-111111111111"));
    }

    [Fact]
    public void A_key_port_wired_from_another_block_does_not_create_a_reference_with_the_configured_key()
    {
        var deviceId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var json = """
        {"nodes":[
          {"id":"producer", "blockTypeId":"WorkflowInput"},
          {"id":"consumer", "blockTypeId":"SetDeviceState", "configuration":{"DeviceId":"DEVICE_ID","CanonicalCapabilityKey":"configured.key"}}
        ],"edges":[
          {"id":"e1","sourceNodeId":"producer","targetNodeId":"consumer","mappings":{"CanonicalCapabilityKey":{"type":"direct","sourceOutputName":"key"}}}
        ]}
        """.Replace("DEVICE_ID", deviceId.ToString(), StringComparison.Ordinal);

        var result = WorkflowReferenceDefinitionReader.Read(workflowId, json);

        result.Should().ContainSingle();
        var reference = result[0];
        reference.DeviceId.Should().Be(deviceId);
        reference.Kind.Should().Be(DeviceReferenceKind.Device);
    }

    [Fact]
    public void A_camera_device_port_wired_from_another_block_does_not_read_the_configured_device()
    {
        var configuredDeviceId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var json = """
        {"nodes":[
          {"id":"producer", "blockTypeId":"WorkflowInput"},
          {"id":"camera", "blockTypeId":"SendCameraNotification", "configuration":{"Device":"CONFIGURED_DEVICE_ID"}}
        ],"edges":[
          {"id":"e1","sourceNodeId":"producer","targetNodeId":"camera","mappings":{"Device":{"type":"direct","sourceOutputName":"device"}}}
        ]}
        """.Replace("CONFIGURED_DEVICE_ID", configuredDeviceId.ToString(), StringComparison.Ordinal);

        var result = WorkflowReferenceDefinitionReader.Read(workflowId, json);

        result.Should().BeEmpty();
    }

    [Fact]
    public void A_configured_device_without_a_wire_is_still_scanned()
    {
        var deviceId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var json = """
        {"nodes":[
          {"id":"read", "blockTypeId":"GetDeviceBoolProperty", "configuration":{"Device":"DEVICE_ID","CanonicalCapabilityKey":"light.isOn"}}
        ],"edges":[]}
        """.Replace("DEVICE_ID", deviceId.ToString(), StringComparison.Ordinal);

        var result = WorkflowReferenceDefinitionReader.Read(workflowId, json);

        result.Should().ContainSingle();
        result[0].DeviceId.Should().Be(deviceId);
    }

    private static readonly Guid Outlet = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static object Literal(object value) => new { type = "literal", literalValue = value };

    private static object TargetOf(Guid device, string key) => new { deviceId = device.ToString("D"), key };

    private static string TargetBlock(string block, Dictionary<string, object> mappings, params object[] moreEdges) => JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "__workflow_input__", blockTypeId = "WorkflowInput" }, new { id = "step", blockTypeId = block } },
        edges = new object[] { new { id = "e1", sourceNodeId = "__workflow_input__", targetNodeId = "step", mappings } }.Concat(moreEdges).ToArray(),
    });

    [Theory]
    [InlineData("SetProperty", DeviceReferenceKind.Write)]
    [InlineData("GetProperty", DeviceReferenceKind.StateRead)]
    [InlineData("WaitForProperty", DeviceReferenceKind.StateRead)]
    [InlineData("AdjustProperty", DeviceReferenceKind.Write)]
    public void A_property_blocks_literal_target_is_a_configured_reference_of_the_node(string block, DeviceReferenceKind kind)
    {
        var workflowId = Guid.NewGuid();
        var json = TargetBlock(block, new() { ["Target"] = Literal(TargetOf(Outlet, "outlet.channels[3].isOn")) });

        WorkflowReferenceDefinitionReader.Read(workflowId, json).Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.ObjectType == "workflow" && reference.ObjectId == workflowId && reference.Reference == "node:step:outlet.channels[3].isOn"
            && reference.DeviceId == Outlet && reference.CapabilityKey == "outlet.channels[3].isOn" && reference.Kind == kind);
    }

    [Fact]
    public void An_adjusted_hue_is_a_write_of_the_configured_lights_colour()
    {
        var json = JsonSerializer.Serialize(new
        {
            nodes = new[] { new { id = "step", blockTypeId = "AdjustHue", configuration = new { Light = Outlet.ToString("D"), Delta = 30 } } },
        });

        WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json).Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.DeviceId == Outlet && reference.CapabilityKey == "light.color" && reference.Kind == DeviceReferenceKind.Write);
    }

    [Fact]
    public void A_literal_targets_channel_is_resolved_against_the_devices_channels()
    {
        var references = WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(),
            TargetBlock("SetProperty", new() { ["Target"] = Literal(TargetOf(Outlet, "outlet.channels[3].isOn")), ["Value"] = Literal(true) }));

        var findings = DeviceModelRevalidator.EvaluateReferences(
            new DeviceModelScanInput(ScanSources.From([new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
                [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
                {
                    Channels = [new ChannelDeclaration(1, "one", "One", Controllable: true)],
                }])]), new Dictionary<ChannelRenumberKey, int?>(), null),
            references, RevalidationMode.Structural, ScanScope.Complete).Findings;

        findings.Should().ContainSingle().Which.Code.Should().Be("device.channel.missing");
    }

    [Fact]
    public void A_literal_target_in_a_sub_canvas_keeps_its_canvas_path()
    {
        var inner = new
        {
            nodes = new object[] { new { id = "bin", blockTypeId = "WorkflowInput" }, new { id = "get", blockTypeId = "GetProperty" } },
            edges = new object[] { new { id = "b1", sourceNodeId = "bin", targetNodeId = "get",
                mappings = new Dictionary<string, object> { ["Target"] = Literal(TargetOf(Outlet, "outlet.isOn")) } } },
        };
        var json = JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "if", blockTypeId = "If", subCanvases = new Dictionary<string, object> { ["then"] = inner } } },
            edges = Array.Empty<object>(),
        });

        WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json).Should().ContainSingle()
            .Which.Reference.Should().Be("node:get:outlet.isOn#if>then");
    }

    [Fact]
    public void A_wired_target_is_decided_at_run_time_and_gives_no_reference()
    {
        var json = JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "in", blockTypeId = "WorkflowInput" }, new { id = "step", blockTypeId = "SetProperty" } },
            edges = new object[] { new { id = "e1", sourceNodeId = "in", targetNodeId = "step",
                mappings = new Dictionary<string, object> { ["Target"] = new { type = "direct", sourceOutputName = "target" } } } },
        });

        WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json).Should().BeEmpty();
    }

    [Fact]
    public void A_literal_target_with_a_second_mapping_on_the_port_gives_no_reference()
    {
        var json = TargetBlock("GetProperty", new() { ["Target"] = Literal(TargetOf(Outlet, "outlet.isOn")) },
            new { id = "e2", sourceNodeId = "other", targetNodeId = "step", mappings = new Dictionary<string, object> { ["Target"] = new { type = "direct", sourceOutputName = "Out" } } });

        WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json).Should().BeEmpty();
    }

    [Theory]
    [InlineData("{\"deviceId\":\"22222222-2222-2222-2222-222222222222\"}")]
    [InlineData("{\"deviceId\":\"22222222-2222-2222-2222-222222222222\",\"key\":\"outlet.isOn\",\"channel\":3}")]
    [InlineData("\"22222222-2222-2222-2222-222222222222:outlet.isOn\"")]
    [InlineData("{\"deviceId\":\"not-a-guid\",\"key\":\"outlet.isOn\"}")]
    public void A_literal_target_its_reader_refuses_gives_no_reference(string literalJson)
    {
        var json = TargetBlock("GetProperty", new() { ["Target"] = Literal(JsonElement.Parse(literalJson)) });

        WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json).Should().BeEmpty();
    }

    [Fact]
    public void A_literal_target_with_a_blank_key_holds_its_device_alone()
    {
        var json = TargetBlock("SetProperty", new() { ["Target"] = Literal(TargetOf(Outlet, "")) });

        WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json).Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.DeviceId == Outlet && reference.Kind == DeviceReferenceKind.Device && reference.CapabilityKey == null);
    }

    [Fact]
    public void A_target_in_the_blocks_configuration_is_not_read()
    {
        var json = JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "step", blockTypeId = "GetProperty", configuration = new { Target = TargetOf(Outlet, "outlet.isOn") } } },
            edges = Array.Empty<object>(),
        });

        WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), json).Should().BeEmpty();
    }
}
