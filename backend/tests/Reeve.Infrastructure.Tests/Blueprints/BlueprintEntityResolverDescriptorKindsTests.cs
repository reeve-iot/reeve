using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Blueprints;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintEntityResolverDescriptorKindsTests
{
    [Fact]
    public void ParseDescriptorKinds_ReadsKeyToKindFromNumericDescriptor()
    {
        const string json =
            """
            {
              "deviceType": 2,
              "capabilities": [
                { "key": "outlet.channels", "kind": 5, "controllable": true, "label": "Sockets" },
                { "key": "outlet.voltage", "kind": 2, "controllable": false, "label": "Voltage" },
                { "key": "outlet.childLock", "kind": 0, "controllable": true, "label": "Child lock" }
              ]
            }
            """;
        using var doc = JsonDocument.Parse(json);

        var kinds = BlueprintEntityResolver.ParseDescriptorKinds(doc);

        kinds["outlet.channels"].Should().Be(CapabilityKind.Channel);
        kinds["outlet.voltage"].Should().Be(CapabilityKind.Number);
        kinds["outlet.childLock"].Should().Be(CapabilityKind.Toggle);
    }

    [Fact]
    public void ParseDescriptorKinds_KeyLookupIsCaseInsensitive()
    {
        const string json =
            """
            { "deviceType": 2, "capabilities": [ { "key": "outlet.Voltage", "kind": 2, "controllable": false, "label": "V" } ] }
            """;
        using var doc = JsonDocument.Parse(json);

        var kinds = BlueprintEntityResolver.ParseDescriptorKinds(doc);

        kinds.ContainsKey("outlet.voltage").Should().BeTrue("capability keys are matched case-insensitively");
    }

    [Fact]
    public void ParseDescriptorKinds_NullOrMalformed_YieldsEmpty()
    {
        BlueprintEntityResolver.ParseDescriptorKinds(null).Should().BeEmpty();

        using var notADescriptor = JsonDocument.Parse("""{ "unexpected": true }""");
        BlueprintEntityResolver.ParseDescriptorKinds(notADescriptor).Should().BeEmpty();
    }

    [Fact]
    public void ParseDescriptorKinds_ListsEveryDeclaredChannelMember()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Appliance,
        [
            new CapabilityAvailability("appliance.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels =
                [
                    new ChannelDeclaration(1, null, "Fridge", false) { Members = [new("targetTemperature", true, 2, 5, 1), new("currentTemperature", false)] },
                    new ChannelDeclaration(2, null, "Oven", true),
                ],
            },
        ]);
        using var doc = JsonSerializer.SerializeToDocument(descriptor, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var kinds = BlueprintEntityResolver.ParseDescriptorKinds(doc);

        kinds.Keys.Should().BeEquivalentTo(
            "appliance.channels",
            "appliance.channels[1].targetTemperature",
            "appliance.channels[1].currentTemperature",
            "appliance.channels[2].isOn");
        kinds["appliance.channels[1].targetTemperature"].Should().Be(CapabilityKind.Number);
        kinds["appliance.channels[2].isOn"].Should().Be(CapabilityKind.Toggle);
    }
}
