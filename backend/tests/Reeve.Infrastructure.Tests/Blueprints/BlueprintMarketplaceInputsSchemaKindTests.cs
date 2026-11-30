using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Blueprints;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintMarketplaceInputsSchemaKindTests
{
    private static string Content(string kindFragment) =>
        """
        {
          "id": "toggle-outlet-power",
          "name": "Toggle outlet power",
          "definitionJson": "{\"nodes\":[{\"id\":\"toggle\",\"blockTypeId\":\"SetDeviceState\",\"configuration\":{\"DeviceId\":\"{{input.device}}\",\"CanonicalCapabilityKey\":\"{{input.channel}}\",__KIND__\"Value\":\"{{input.on}}\"}}],\"edges\":[]}",
          "inputs": [
            { "name": "device", "label": "Outlet", "required": true, "selector": { "type": "device", "deviceType": "Outlet" } },
            { "name": "channel", "label": "Socket", "required": true, "selector": { "type": "capability", "deviceInputName": "device" } },
            { "name": "on", "label": "Power on", "required": true, "selector": { "type": "boolean" } }
          ]
        }
        """.Replace("__KIND__", kindFragment);

    [Fact]
    public void BuildInputsSchemaJson_InjectsCapabilityKindOntoConsumedCapabilitySelector()
    {
        var json = BlueprintMarketplaceService.BuildInputsSchemaJson("toggle-outlet-power", Content("\\\"Kind\\\":0,"));

        using var doc = JsonDocument.Parse(json!);
        var inputs = doc.RootElement.EnumerateArray().ToList();

        var channel = inputs.Single(i => i.GetProperty("name").GetString() == "channel");
        channel.GetProperty("selector").GetProperty("capabilityKinds").EnumerateArray().Select(k => k.GetString())
            .Should().Equal("Toggle");

        var device = inputs.Single(i => i.GetProperty("name").GetString() == "device");
        device.GetProperty("selector").TryGetProperty("capabilityKinds", out _).Should().BeFalse();
        device.GetProperty("selector").GetProperty("deviceType").GetString().Should().Be("Outlet");
    }

    [Fact]
    public void BuildInputsSchemaJson_CapabilityNotConsumedByCommand_LeavesSelectorUnannotated()
    {
        const string readOnly =
            """
            {
              "id": "read",
              "name": "Read",
              "definitionJson": "{\"nodes\":[{\"id\":\"start\",\"blockTypeId\":\"WorkflowInput\",\"configuration\":{}}],\"edges\":[]}",
              "inputs": [
                { "name": "device", "label": "Device", "required": true, "selector": { "type": "device" } },
                { "name": "channel", "label": "Cap", "required": true, "selector": { "type": "capability", "deviceInputName": "device" } }
              ]
            }
            """;

        var json = BlueprintMarketplaceService.BuildInputsSchemaJson("read", readOnly);

        using var doc = JsonDocument.Parse(json!);
        var channel = doc.RootElement.EnumerateArray().Single(i => i.GetProperty("name").GetString() == "channel");
        channel.GetProperty("selector").TryGetProperty("capabilityKinds", out _).Should().BeFalse();
    }

    [Fact]
    public void BuildInputsSchemaJson_PropertyStringTarget_InjectsEveryKindThatGivesString()
    {
        const string content =
            """
            {
              "id": "lock-door",
              "name": "Lock door",
              "definitionJson": "{\"nodes\":[{\"id\":\"n\",\"blockTypeId\":\"SetProperty\",\"configuration\":{},\"typeArguments\":{\"T\":\"String\"}}],\"edges\":[{\"id\":\"e\",\"sourceNodeId\":\"__workflow_input__\",\"targetNodeId\":\"n\",\"mappings\":{\"Target\":{\"type\":\"literal\",\"literalValue\":{\"deviceId\":\"{{input.device}}\",\"key\":\"{{input.state}}\"}}}}]}",
              "inputs": [
                { "name": "device", "label": "Lock", "required": true, "selector": { "type": "device" } },
                { "name": "state", "label": "State", "required": true, "selector": { "type": "capability", "deviceInputName": "device" } }
              ]
            }
            """;

        var json = BlueprintMarketplaceService.BuildInputsSchemaJson("lock-door", content);

        using var doc = JsonDocument.Parse(json!);
        var state = doc.RootElement.EnumerateArray().Single(i => i.GetProperty("name").GetString() == "state");
        state.GetProperty("selector").GetProperty("capabilityKinds").EnumerateArray().Select(k => k.GetString())
            .Should().BeEquivalentTo("Enum", "Text", "OpenEnum");
    }
}
