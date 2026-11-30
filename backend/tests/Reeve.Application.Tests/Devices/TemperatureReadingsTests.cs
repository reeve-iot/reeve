using AwesomeAssertions;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Application.Tests.Devices;

public sealed class TemperatureReadingsTests
{
    private static CapabilityAvailabilityDescriptor Declaring(DeviceType type, params (string Key, CapabilityKind Kind)[] capabilities) =>
        new(type, [.. capabilities.Select(capability => new CapabilityAvailability(capability.Key, capability.Kind, false, capability.Key))]);

    [Fact]
    public void A_source_declaring_a_measured_temperature_counts()
    {
        TemperatureReadings.AnyDeclared("Sensor", [Declaring(DeviceType.Sensor, ("sensor.temperature", CapabilityKind.Number))])
            .Should().BeTrue();
        TemperatureReadings.AnyDeclared("Climate", [Declaring(DeviceType.Climate, ("climate.currentTemperature", CapabilityKind.Number))])
            .Should().BeTrue();
    }

    [Fact]
    public void A_target_or_colour_temperature_is_not_a_reading()
    {
        var lamp = Declaring(DeviceType.Light, ("light.isOn", CapabilityKind.Toggle), ("light.colorTemperature", CapabilityKind.Number));
        var thermostat = Declaring(DeviceType.Climate, ("climate.targetTemperature", CapabilityKind.Number));

        TemperatureReadings.AnyDeclared("Light", [lamp]).Should().BeFalse();
        TemperatureReadings.AnyDeclared("Climate", [thermostat]).Should().BeFalse();
    }

    [Fact]
    public void Any_one_source_declaring_a_reading_is_enough()
    {
        var motionOnly = Declaring(DeviceType.Sensor, ("sensor.motion", CapabilityKind.Toggle));
        var withTemperature = Declaring(DeviceType.Sensor, ("sensor.temperature", CapabilityKind.Number));

        TemperatureReadings.AnyDeclared("Sensor", [motionOnly]).Should().BeFalse();
        TemperatureReadings.AnyDeclared("Sensor", [motionOnly, withTemperature]).Should().BeTrue();
    }

    [Fact]
    public void A_source_without_a_descriptor_declares_what_its_type_can_read()
    {
        TemperatureReadings.AnyDeclared("WaterHeater", [null]).Should().BeTrue();
        TemperatureReadings.AnyDeclared("Light", [null]).Should().BeFalse();
        TemperatureReadings.AnyDeclared("NotAType", [null]).Should().BeFalse();
    }

    [Fact]
    public void A_device_with_no_sources_declares_nothing()
    {
        TemperatureReadings.AnyDeclared("Sensor", []).Should().BeFalse();
    }
}
