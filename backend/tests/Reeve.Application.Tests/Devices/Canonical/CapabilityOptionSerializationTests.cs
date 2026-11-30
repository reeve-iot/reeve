using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class CapabilityOptionSerializationTests
{
    private static CapabilityAvailability Rooms() => new(
        "vacuum.selectedAreas", CapabilityKind.TokenSet, Controllable: true, "Rooms",
        AllowedTokens: ["Kuchnia", "Salon"]);

    [Fact]
    public void Options_round_trip_through_the_descriptor_column()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Vacuum,
        [
            Rooms() with
            {
                Options = [new CapabilityOption("Kuchnia", SourceId: "1"), new CapabilityOption("Salon", "2", ["vacuum"])],
            },
        ]);

        var json = JsonSerializer.Serialize(descriptor, CapabilityDescriptorSerialization.Options);
        var back = JsonSerializer.Deserialize<CapabilityAvailabilityDescriptor>(json, CapabilityDescriptorSerialization.Options)!;

        back.Capabilities.Single().Options.Should().BeEquivalentTo(descriptor.Capabilities.Single().Options,
            o => o.WithStrictOrdering());
    }

    [Fact]
    public void A_row_written_before_options_existed_reads_back_with_none()
    {
        const string json = """
            {"deviceType":15,"capabilities":[{"key":"vacuum.selectedAreas","kind":7,"controllable":true,"label":"Rooms","allowedTokens":["Kuchnia","Salon"],"isCritical":false}]}
            """;

        var back = JsonSerializer.Deserialize<CapabilityAvailabilityDescriptor>(json, CapabilityDescriptorSerialization.Options)!;

        var capability = back.Capabilities.Single();
        capability.Options.Should().BeNull();
        capability.AllowedTokens.Should().Equal("Kuchnia", "Salon");
    }

    [Fact]
    public void A_capability_without_options_serialises_exactly_the_members_it_had_before()
    {
        var json = JsonSerializer.Serialize(Rooms(), CapabilityDescriptorSerialization.Options);

        JsonNode.Parse(json)!.AsObject().Select(p => p.Key).Should()
            .Equal("key", "kind", "controllable", "label", "allowedTokens", "isCritical");
    }

    [Fact]
    public void An_option_without_a_source_id_or_meaning_writes_only_its_token()
    {
        var json = JsonSerializer.Serialize(new CapabilityOption("Kuchnia"), CapabilityDescriptorSerialization.Options);

        json.Should().Be("{\"token\":\"Kuchnia\"}");
    }
}
