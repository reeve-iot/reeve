using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class CriticalCapabilityOverridesTests
{
    private const string PowerKey = "outlet.isOn";
    private const string MeterKey = "outlet.voltage";

    private static string Json(params string[] keys)
        => System.Text.Json.JsonSerializer.Serialize(keys);

    private static CapabilityAvailabilityDescriptor Outlet()
        => new(
            DeviceType.Outlet,
            new[]
            {
                new CapabilityAvailability(PowerKey, CapabilityKind.Toggle, Controllable: true, Label: "Power"),
                new CapabilityAvailability(MeterKey, CapabilityKind.Number, Controllable: false, Label: "Voltage", Unit: "volt"),
            });

    [Fact]
    public void CapabilityAvailability_IsCritical_DefaultsFalse_WhenUnset()
    {
        var descriptor = Outlet();

        descriptor.Capabilities.Should().NotBeEmpty().And.OnlyContain(c => c.IsCritical == false);
    }

    [Fact]
    public void Apply_FlaggedKey_MarksOnlyThatCapabilityCritical()
    {
        var descriptor = Outlet();

        var result = CriticalCapabilityOverrides.Apply(descriptor, Json(PowerKey));

        result.Should().NotBeNull();
        result.Should().NotBeSameAs(descriptor);
        result!.Capabilities.Single(c => c.Key == PowerKey).IsCritical.Should().BeTrue();
        result.Capabilities.Single(c => c.Key == MeterKey).IsCritical.Should().BeFalse();

        var power = result.Capabilities.Single(c => c.Key == PowerKey);
        power.Kind.Should().Be(CapabilityKind.Toggle);
        power.Controllable.Should().BeTrue();
        power.Label.Should().Be("Power");

        descriptor.Capabilities.Should().NotBeEmpty().And.OnlyContain(c => c.IsCritical == false);
    }

    [Fact]
    public void Apply_FlaggedKey_RoundTripsThroughDescriptor()
    {
        var descriptor = Outlet();

        var result = CriticalCapabilityOverrides.Apply(descriptor, Json(PowerKey));

        var flagged = result!.Capabilities.Single(c => c.Key == PowerKey);
        flagged.IsCritical.Should().BeTrue();
    }

    [Fact]
    public void Apply_NullJson_ReturnsInputReference_Unchanged()
    {
        var descriptor = Outlet();

        var result = CriticalCapabilityOverrides.Apply(descriptor, null);

        result.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void Apply_WhitespaceJson_ReturnsInputReference_Unchanged()
    {
        var descriptor = Outlet();

        var result = CriticalCapabilityOverrides.Apply(descriptor, "   ");

        result.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void Apply_EmptyArrayJson_ReturnsInputReference_Unchanged()
    {
        var descriptor = Outlet();

        var result = CriticalCapabilityOverrides.Apply(descriptor, "[]");

        result.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void Apply_MalformedJson_ReturnsInputReference_AndDoesNotThrow()
    {
        var descriptor = Outlet();

        var act = () => CriticalCapabilityOverrides.Apply(descriptor, "{ not an array");

        act.Should().NotThrow();
        act().Should().BeSameAs(descriptor);
    }

    [Fact]
    public void Apply_NullDescriptor_ReturnsNull()
    {
        var result = CriticalCapabilityOverrides.Apply(null, Json(PowerKey));

        result.Should().BeNull();
    }

    [Fact]
    public void Apply_NoMatchingKey_ReturnsInputReference_Unchanged()
    {
        var descriptor = Outlet();

        var result = CriticalCapabilityOverrides.Apply(descriptor, Json("some.other.key"));

        result.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void Apply_CaseDifferingKey_DoesNotMatch()
    {
        var descriptor = Outlet();

        var result = CriticalCapabilityOverrides.Apply(descriptor, Json("OUTLET.ISON"));

        result.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void Apply_DescriptorAlreadyCritical_ReturnsInputReference_Unchanged()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Outlet,
            new[]
            {
                new CapabilityAvailability(PowerKey, CapabilityKind.Toggle, Controllable: true, Label: "Power", IsCritical: true),
            });

        var result = CriticalCapabilityOverrides.Apply(descriptor, Json(PowerKey));

        result.Should().BeSameAs(descriptor);
    }
}
