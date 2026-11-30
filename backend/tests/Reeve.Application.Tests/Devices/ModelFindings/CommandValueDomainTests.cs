using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Application.Devices.ModelFindings;
using Xunit;

namespace Reeve.Application.Tests.Devices.ModelFindings;

public sealed class CommandValueDomainTests
{
    private static readonly CanonicalCapabilityDescriptor Percent =
        new("light.brightness", CapabilityKind.Number, "Brightness", Min: 0, Max: 100);

    private static readonly CanonicalCapabilityDescriptor Lock =
        new("lock.lockState", CapabilityKind.Enum, "State", AllowedTokens: ["locked", "unlocked", "jammed"]);

    private static CapabilityAvailability Instance(double? min = null, double? max = null, params string[] tokens) =>
        new("k", CapabilityKind.Number, true, "K", AllowedTokens: tokens.Length == 0 ? null : tokens, Min: min, Max: max);

    [Fact]
    public void A_number_must_sit_inside_the_tighter_of_the_catalog_and_the_instance_range()
    {
        CommandValueDomain.Fits(DeviceCommandValue.Number("light.brightness", 50), Percent, Instance(max: 40)).Should().BeFalse();
        CommandValueDomain.Fits(DeviceCommandValue.Number("light.brightness", 30), Percent, Instance(min: 40)).Should().BeFalse();
        CommandValueDomain.Fits(DeviceCommandValue.Number("light.brightness", 50), Percent, Instance(min: 10, max: 60)).Should().BeTrue();
        CommandValueDomain.Fits(DeviceCommandValue.Number("light.brightness", 150), Percent, Instance(max: 200)).Should().BeFalse();
    }

    [Fact]
    public void A_bound_declared_on_one_side_only_still_applies()
    {
        var unbounded = new CanonicalCapabilityDescriptor("light.level", CapabilityKind.Number, "Level");

        CommandValueDomain.Fits(DeviceCommandValue.Number("light.brightness", -1), Percent, Instance()).Should().BeFalse();
        CommandValueDomain.Fits(DeviceCommandValue.Number("light.brightness", 101), Percent, Instance()).Should().BeFalse();
        CommandValueDomain.Fits(DeviceCommandValue.Number("light.level", 5), unbounded, Instance(min: 10)).Should().BeFalse();
        CommandValueDomain.Fits(DeviceCommandValue.Number("light.level", 50), unbounded, Instance(max: 40)).Should().BeFalse();
        CommandValueDomain.Fits(DeviceCommandValue.Number("light.level", 1e9), unbounded, Instance()).Should().BeTrue();
    }

    [Fact]
    public void A_token_must_be_one_the_catalog_allows_and_the_instance_has_not_narrowed_away()
    {
        CommandValueDomain.Fits(DeviceCommandValue.Enum("lock.lockState", "ajar"), Lock, Instance()).Should().BeFalse();
        CommandValueDomain.Fits(DeviceCommandValue.Enum("lock.lockState", "jammed"), Lock, Instance(tokens: ["locked", "unlocked"])).Should().BeFalse();
        CommandValueDomain.Fits(DeviceCommandValue.Enum("lock.lockState", "locked"), Lock, Instance(tokens: ["locked", "unlocked"])).Should().BeTrue();
    }

    [Fact]
    public void Every_member_of_a_token_set_must_be_offered_by_the_instance()
    {
        var areas = new CanonicalCapabilityDescriptor("vacuum.selectedAreas", CapabilityKind.TokenSet, "Areas");

        CommandValueDomain.Fits(DeviceCommandValue.TokenSet("vacuum.selectedAreas", ["Kitchen", "Hall"]), areas, Instance(tokens: ["Kitchen"])).Should().BeFalse();
        CommandValueDomain.Fits(DeviceCommandValue.TokenSet("vacuum.selectedAreas", ["Kitchen"]), areas, Instance(tokens: ["Kitchen"])).Should().BeTrue();
        CommandValueDomain.Fits(DeviceCommandValue.TokenSet("vacuum.selectedAreas", ["Anything"]), areas, Instance()).Should().BeTrue();
    }

    [Fact]
    public void A_value_of_the_wrong_shape_or_kind_is_not_a_domain_question()
    {
        CommandValueDomain.Fits(DeviceCommandValue.Toggle("light.brightness", true), Percent, Instance(max: 1)).Should().BeTrue();
        CommandValueDomain.Fits(DeviceCommandValue.Number("light.brightness", double.NaN), Percent, Instance(max: 1)).Should().BeTrue();
        CommandValueDomain.Fits(DeviceCommandValue.Number("light.brightness", double.PositiveInfinity), Percent, Instance(max: 1)).Should().BeTrue();
        CommandValueDomain.Fits(DeviceCommandValue.Number("light.brightness", double.NegativeInfinity), Percent, Instance(min: 1)).Should().BeTrue();
        CommandValueDomain.Fits(DeviceCommandValue.Number("unknown.key", 1000), null, Instance(max: 1)).Should().BeTrue();
    }
}
