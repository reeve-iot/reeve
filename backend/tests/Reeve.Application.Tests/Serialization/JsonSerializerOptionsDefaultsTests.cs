using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Serialization;

namespace Reeve.Application.Tests.Serialization;

public sealed class JsonSerializerOptionsDefaultsTests
{
    private sealed record SamplePayload(string DeviceName, int? OptionalCount);

    private sealed record EnumBearingPayload(DeviceType DeviceType, CapabilityKind Kind);

    [Fact]
    public void CanonicalWire_is_case_insensitive()
    {
        JsonSerializerOptionsDefaults.CanonicalWire.PropertyNameCaseInsensitive.Should().BeTrue();
    }

    [Fact]
    public void CanonicalWire_uses_camelCase_naming_policy()
    {
        JsonSerializerOptionsDefaults.CanonicalWire.PropertyNamingPolicy
            .Should().BeSameAs(JsonNamingPolicy.CamelCase);

        var json = JsonSerializer.Serialize(
            new SamplePayload("Living Room", 3),
            JsonSerializerOptionsDefaults.CanonicalWire);

        json.Should().Contain("\"deviceName\"").And.NotContain("\"DeviceName\"");
    }

    [Fact]
    public void CanonicalWire_never_ignores_members()
    {
        JsonSerializerOptionsDefaults.CanonicalWire.DefaultIgnoreCondition
            .Should().Be(JsonIgnoreCondition.Never);

        var json = JsonSerializer.Serialize(
            new SamplePayload("Kitchen", null),
            JsonSerializerOptionsDefaults.CanonicalWire);

        json.Should().Contain("\"optionalCount\":null");
    }

    [Fact]
    public void CanonicalWire_matches_Web_effective_options()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        JsonSerializerOptionsDefaults.CanonicalWire.PropertyNameCaseInsensitive
            .Should().Be(web.PropertyNameCaseInsensitive);
        JsonSerializerOptionsDefaults.CanonicalWire.PropertyNamingPolicy
            .Should().BeSameAs(web.PropertyNamingPolicy);
        JsonSerializerOptionsDefaults.CanonicalWire.DefaultIgnoreCondition
            .Should().Be(web.DefaultIgnoreCondition);
    }

    [Fact]
    public void CanonicalWire_round_trips_PascalCase_payload_case_insensitively()
    {
        var pascalOptions = new JsonSerializerOptions { PropertyNamingPolicy = null };
        var pascalJson = JsonSerializer.Serialize(new SamplePayload("Hall", 7), pascalOptions);
        pascalJson.Should().Contain("\"DeviceName\"");

        var round = JsonSerializer.Deserialize<SamplePayload>(
            pascalJson, JsonSerializerOptionsDefaults.CanonicalWire);

        round.Should().NotBeNull();
        round!.DeviceName.Should().Be("Hall");
        round.OptionalCount.Should().Be(7);
    }

    [Fact]
    public void CanonicalWire_round_trips_default_Web_serialized_payload()
    {
        var original = new SamplePayload("Garage", 42);
        var webJson = JsonSerializer.Serialize(original, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var round = JsonSerializer.Deserialize<SamplePayload>(
            webJson, JsonSerializerOptionsDefaults.CanonicalWire);

        round.Should().Be(original);
    }

    [Fact]
    public void CanonicalWire_serializes_enums_as_string_member_names()
    {
        var json = JsonSerializer.Serialize(
            new EnumBearingPayload(DeviceType.Light, CapabilityKind.Number),
            JsonSerializerOptionsDefaults.CanonicalWire);

        json.Should().Contain("\"deviceType\":\"Light\"");
        json.Should().Contain("\"kind\":\"Number\"");
        json.Should().NotContain("\"deviceType\":1");
        json.Should().NotContain("\"kind\":2");
    }

    [Fact]
    public void CapabilityDescriptorOptions_serializes_enums_as_numeric_ordinals()
    {
        var json = JsonSerializer.Serialize(
            new EnumBearingPayload(DeviceType.Light, CapabilityKind.Number),
            CapabilityDescriptorSerialization.Options);

        json.Should().Contain("\"deviceType\":1");
        json.Should().Contain("\"kind\":2");
        json.Should().NotContain("\"deviceType\":\"Light\"");
        json.Should().NotContain("\"kind\":\"Number\"");
    }

    [Fact]
    public void CanonicalWire_and_CapabilityDescriptorOptions_diverge_on_enum_wire_form()
    {
        var payload = new EnumBearingPayload(DeviceType.Light, CapabilityKind.Number);

        var wire = JsonSerializer.Serialize(payload, JsonSerializerOptionsDefaults.CanonicalWire);
        var storage = JsonSerializer.Serialize(payload, CapabilityDescriptorSerialization.Options);

        wire.Should().NotBe(storage,
            "CanonicalWire emits enum member-name strings for the HTTP/SignalR wire while the descriptor " +
            "storage options emit numeric ordinals for the DB column — this divergence is intentional " +
            "(append-only ordinal storage) and must not be accidentally unified");
    }

    [Fact]
    public void CanonicalWire_round_trips_enum_bearing_payload_by_value()
    {
        var original = new EnumBearingPayload(DeviceType.Climate, CapabilityKind.Color);

        var json = JsonSerializer.Serialize(original, JsonSerializerOptionsDefaults.CanonicalWire);
        var round = JsonSerializer.Deserialize<EnumBearingPayload>(
            json, JsonSerializerOptionsDefaults.CanonicalWire);

        round.Should().Be(original);
    }

    [Fact]
    public void CapabilityDescriptorOptions_round_trips_enum_bearing_payload_by_value()
    {
        var original = new EnumBearingPayload(DeviceType.Climate, CapabilityKind.Color);

        var json = JsonSerializer.Serialize(original, CapabilityDescriptorSerialization.Options);
        var round = JsonSerializer.Deserialize<EnumBearingPayload>(
            json, CapabilityDescriptorSerialization.Options);

        round.Should().Be(original);
    }
}
