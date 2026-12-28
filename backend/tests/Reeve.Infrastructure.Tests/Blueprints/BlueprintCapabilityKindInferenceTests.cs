using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Application.Blueprints;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintCapabilityKindInferenceTests
{
    private const string ToggleOutletTemplate =
        """
        {
          "id": "toggle-outlet-power",
          "name": "Toggle outlet power",
          "definitionJson": "{\"nodes\":[{\"id\":\"start\",\"blockTypeId\":\"WorkflowInput\",\"configuration\":{}},{\"id\":\"toggle\",\"blockTypeId\":\"SetDeviceState\",\"configuration\":{\"DeviceId\":\"{{input.device}}\",\"CanonicalCapabilityKey\":\"{{input.channel}}\",__KIND__\"Value\":\"{{input.on}}\"}}],\"edges\":[]}",
          "inputs": [
            { "name": "device", "label": "Outlet", "required": true, "selector": { "type": "device", "deviceType": "Outlet" } },
            { "name": "channel", "label": "Socket", "required": true, "selector": { "type": "capability", "deviceInputName": "device" } },
            { "name": "on", "label": "Power on", "required": true, "selector": { "type": "boolean" } }
          ]
        }
        """;

    private static CapabilitySelector ParseChannelSelector(string content)
    {
        using var doc = JsonDocument.Parse(content);
        var inputs = BlueprintInputSchemaValidator.ValidateAndParse("toggle-outlet-power", doc.RootElement);
        return inputs.Single(i => i.Name == "channel").Selector.Should().BeOfType<CapabilitySelector>().Subject;
    }

    [Fact]
    public void CapabilitySelector_ConsumedBySetDeviceStateToggle_InfersToggle()
    {
        var sel = ParseChannelSelector(ToggleOutletTemplate.Replace("__KIND__", "\\\"Kind\\\":0,"));
        sel.RequiredCapabilityKinds.Should().Equal(CapabilityKind.Toggle);
    }

    [Fact]
    public void CapabilitySelector_ConsumedBySetDeviceStateNumber_InfersNumber()
    {
        var sel = ParseChannelSelector(ToggleOutletTemplate.Replace("__KIND__", "\\\"Kind\\\":2,"));
        sel.RequiredCapabilityKinds.Should().Equal(CapabilityKind.Number);
    }

    [Fact]
    public void CapabilitySelector_ConsumedBySetDeviceStateNoKind_DefaultsToggle()
    {
        var sel = ParseChannelSelector(ToggleOutletTemplate.Replace("__KIND__", ""));
        sel.RequiredCapabilityKinds.Should().Equal(CapabilityKind.Toggle);
    }

    [Fact]
    public void CapabilitySelector_NotConsumedByAnySetNode_LeavesKindNull()
    {
        const string content =
            """
            {
              "id": "read-only",
              "name": "Read only",
              "definitionJson": "{\"nodes\":[{\"id\":\"start\",\"blockTypeId\":\"WorkflowInput\",\"configuration\":{}}],\"edges\":[]}",
              "inputs": [
                { "name": "device", "label": "Device", "required": true, "selector": { "type": "device" } },
                { "name": "channel", "label": "Capability", "required": true, "selector": { "type": "capability", "deviceInputName": "device" } }
              ]
            }
            """;
        var sel = ParseChannelSelector(content);
        sel.RequiredCapabilityKinds.Should().BeNull();
    }

    private static string PropertyBlueprint(string blockTypeId, string? term, string key = "{{input.channel}}",
        string device = "{{input.device}}")
    {
        var node = new JsonObject { ["id"] = "n", ["blockTypeId"] = blockTypeId, ["configuration"] = new JsonObject() };
        if (term is not null)
            node["typeArguments"] = new JsonObject { ["T"] = term };
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(new JsonObject { ["id"] = "__workflow_input__", ["blockTypeId"] = "WorkflowInput", ["configuration"] = new JsonObject() }, node),
            ["edges"] = new JsonArray(new JsonObject
            {
                ["id"] = "e", ["sourceNodeId"] = "__workflow_input__", ["targetNodeId"] = "n",
                ["mappings"] = new JsonObject
                {
                    ["Target"] = new JsonObject
                    {
                        ["type"] = "literal",
                        ["literalValue"] = new JsonObject { ["deviceId"] = device, ["key"] = key },
                    },
                },
            }),
        };
        var content = JsonNode.Parse(ToggleOutletTemplate.Replace("__KIND__", ""))!;
        content["definitionJson"] = definition.ToJsonString();
        return content.ToJsonString();
    }

    [Theory]
    [InlineData("SetProperty", "Boolean", new[] { CapabilityKind.Toggle })]
    [InlineData("SetProperty", "Number", new[] { CapabilityKind.Number })]
    [InlineData("SetProperty", "String", new[] { CapabilityKind.Enum, CapabilityKind.Text, CapabilityKind.OpenEnum })]
    [InlineData("SetProperty", "Collection<String>", new[] { CapabilityKind.TokenSet })]
    [InlineData("GetProperty", "Number", new[] { CapabilityKind.Number })]
    [InlineData("WaitForProperty", "Boolean", new[] { CapabilityKind.Toggle })]
    public void CapabilitySelector_NamedByAPropertyTargetKey_AdmitsTheKindsThatGiveT(string blockTypeId, string term, CapabilityKind[] kinds)
    {
        var sel = ParseChannelSelector(PropertyBlueprint(blockTypeId, term));
        sel.RequiredCapabilityKinds.Should().BeEquivalentTo(kinds);
    }

    [Fact]
    public void CapabilitySelector_NamedByAnAdjustedPropertyTargetKey_AdmitsNumbers()
    {
        var sel = ParseChannelSelector(PropertyBlueprint("AdjustProperty", term: null));
        sel.RequiredCapabilityKinds.Should().BeEquivalentTo([CapabilityKind.Number]);
    }

    [Theory]
    [InlineData("SetProperty", null)]
    [InlineData("SetProperty", "Int")]
    [InlineData("SendNotification", "Boolean")]
    public void CapabilitySelector_PropertyTargetWithoutAPropertyT_OrOnAnotherBlock_LeavesKindsNull(string blockTypeId, string? term)
    {
        var sel = ParseChannelSelector(PropertyBlueprint(blockTypeId, term));
        sel.RequiredCapabilityKinds.Should().BeNull();
    }

    [Fact]
    public void CapabilitySelector_PropertyTargetKeyNotAPlaceholder_LeavesKindsNull()
    {
        var sel = ParseChannelSelector(PropertyBlueprint("SetProperty", "Boolean", key: "light.isOn"));
        sel.RequiredCapabilityKinds.Should().BeNull();
    }

    [Theory]
    [InlineData("{{input.other}}")]
    [InlineData("11111111-1111-1111-1111-111111111111")]
    public void CapabilitySelector_PropertyTargetOnAnotherDeviceThanTheSelectors_IsRefused(string device)
    {
        var act = () => ParseChannelSelector(PropertyBlueprint("SetProperty", "Boolean", device: device));

        act.Should().Throw<InvalidBlueprintInputSchemaException>().WithMessage("*deviceInputName*");
    }
}
