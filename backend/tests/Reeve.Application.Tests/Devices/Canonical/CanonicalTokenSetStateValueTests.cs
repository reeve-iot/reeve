using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Serialization;
using Xunit;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class CanonicalTokenSetStateValueTests
{
    [Fact]
    public void A_TokenSet_value_carries_its_tokens_across_the_canonical_wire()
    {
        var value = new CanonicalCapabilityStateValue(
            CapabilityKind.TokenSet) { Tokens = new[] { "kitchen", "hallway" } };

        var json = JsonSerializer.Serialize(value, JsonSerializerOptionsDefaults.CanonicalWire);
        var read = JsonSerializer.Deserialize<CanonicalCapabilityStateValue>(
            json, JsonSerializerOptionsDefaults.CanonicalWire);

        read!.Kind.Should().Be(CapabilityKind.TokenSet);
        read.Tokens.Should().Equal("kitchen", "hallway");

        json.Should().Contain("\"tokens\":[\"kitchen\",\"hallway\"]");
    }

    [Fact]
    public void An_empty_TokenSet_stays_an_empty_array_on_the_wire_rather_than_disappearing()
    {
        var value = new CanonicalCapabilityStateValue(CapabilityKind.TokenSet) { Tokens = Array.Empty<string>() };

        var json = JsonSerializer.Serialize(value, JsonSerializerOptionsDefaults.CanonicalWire);

        json.Should().Contain("\"tokens\":[]");
        JsonSerializer.Deserialize<CanonicalCapabilityStateValue>(json, JsonSerializerOptionsDefaults.CanonicalWire)!
            .Tokens.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void A_TokenSet_that_was_never_reported_is_an_explicit_null_not_an_empty_array()
    {
        var value = new CanonicalCapabilityStateValue(CapabilityKind.TokenSet);

        var json = JsonSerializer.Serialize(value, JsonSerializerOptionsDefaults.CanonicalWire);

        json.Should().Contain("\"tokens\":null");
    }
}
