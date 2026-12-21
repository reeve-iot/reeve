using AwesomeAssertions;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class ChannelMemberCommandTests
{
    private static DiscoveredToggleFeature Toggle(bool controllable = true) => new("state", "State", controllable);
    private static DiscoveredNumericFeature Numeric(bool controllable = true, double? min = null, double? max = null) => new("metric", "Metric", controllable, min, max);

    private static DeviceCommand Validate(DeviceType type, CapabilityAvailabilityDescriptor descriptor, params DeviceCommandValue[] values) =>
        DeviceService.BuildValidatedCanonicalCommand(
            type, values, descriptor, CanonicalCapabilityCatalog.All[type], new DeviceService.CommandTargets(descriptor, []));

    private static Action Refused(DeviceType type, CapabilityAvailabilityDescriptor descriptor, params DeviceCommandValue[] values) =>
        () => Validate(type, descriptor, values);

    private static CapabilityAvailabilityDescriptor DimmablePlug() => DiscoveredDeviceDescriptors.Build(new DiscoveredOutletDevice(
        "plug", "Plug", null,
        Channels:
        [
            new DiscoveredSwitchChannel(0, "Plug", "s0", true)
            {
                Members = [new DiscoveredChannelMember("brightness", "b0", "Brightness", true, 10, 80, 1)],
            },
        ]))!;

    private static CapabilityAvailabilityDescriptor Fridge() => DiscoveredDeviceDescriptors.Build(new DiscoveredApplianceDevice("fridge", "Fridge", null)
    {
        Channels =
        [
            new DiscoveredApplianceChannel(0, "Fridge")
            {
                Members =
                [
                    new DiscoveredChannelMember("targetTemperature", "t0", "Target", true, 2, 8, 1),
                    new DiscoveredChannelMember("currentTemperature", "c0", "Current", false),
                ],
            },
        ],
    })!;

    [Fact]
    public void A_brightness_inside_the_declared_range_is_accepted_for_the_outlet_channel()
    {
        var command = Validate(DeviceType.Outlet, DimmablePlug(), DeviceCommandValue.Number("outlet.channels[0].brightness", 50));

        command.Values.Single().Key.Should().Be("outlet.channels[0].brightness");
    }

    [Theory]
    [InlineData(5)]
    [InlineData(90)]
    [InlineData(150)]
    public void A_brightness_outside_the_range_the_channel_declares_is_refused(double brightness)
    {
        Refused(DeviceType.Outlet, DimmablePlug(), DeviceCommandValue.Number("outlet.channels[0].brightness", brightness))
            .Should().Throw<InvalidDeviceCommandException>().WithMessage("*brightness*");
    }

    [Fact]
    public void A_channel_member_refuses_a_value_of_the_wrong_kind()
    {
        Refused(DeviceType.Outlet, DimmablePlug(), DeviceCommandValue.Toggle("outlet.channels[0].brightness", true))
            .Should().Throw<InvalidDeviceCommandException>().WithMessage("*expects a Number*");
    }

    [Fact]
    public void A_channel_that_was_never_declared_is_out_of_range()
    {
        Refused(DeviceType.Outlet, DimmablePlug(), DeviceCommandValue.Number("outlet.channels[3].brightness", 50))
            .Should().Throw<InvalidDeviceCommandException>().WithMessage("*out of range*");
    }

    [Fact]
    public void An_outlet_channel_isOn_keeps_its_old_meaning_beside_the_new_members()
    {
        Validate(DeviceType.Outlet, DimmablePlug(), DeviceCommandValue.Toggle("outlet.channels[0].isOn", true))
            .Values.Single().BoolValue.Should().BeTrue();
    }

    [Fact]
    public void A_payload_from_a_plugin_that_declares_no_members_still_switches_the_channel()
    {
        var descriptor = DiscoveredDeviceDescriptors.Build(new DiscoveredSwitchDevice(
            "switch", "Switch", null, Channels: [new DiscoveredSwitchChannel(1, "Two", "s1", true)]))!;

        Validate(DeviceType.Switch, descriptor, DeviceCommandValue.Toggle("switch.channels[1].isOn", false))
            .Values.Single().BoolValue.Should().BeFalse();
        Refused(DeviceType.Switch, descriptor, DeviceCommandValue.Number("switch.channels[1].brightness", 5))
            .Should().Throw<InvalidDeviceCommandException>();
    }

    [Fact]
    public void A_cabinet_setpoint_inside_its_range_is_accepted()
    {
        Validate(DeviceType.Appliance, Fridge(), DeviceCommandValue.Number("appliance.channels[0].targetTemperature", 4))
            .Values.Single().NumberValue.Should().Be(4);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    public void A_cabinet_setpoint_outside_its_range_is_refused(double setpoint)
    {
        Refused(DeviceType.Appliance, Fridge(), DeviceCommandValue.Number("appliance.channels[0].targetTemperature", setpoint))
            .Should().Throw<InvalidDeviceCommandException>();
    }

    [Fact]
    public void A_cabinet_reading_cannot_be_commanded()
    {
        Refused(DeviceType.Appliance, Fridge(), DeviceCommandValue.Number("appliance.channels[0].currentTemperature", 4))
            .Should().Throw<InvalidDeviceCommandException>().WithMessage("*not controllable*");
    }

    [Fact]
    public void A_cabinet_that_declares_no_isOn_cannot_be_switched()
    {
        Refused(DeviceType.Appliance, Fridge(), DeviceCommandValue.Toggle("appliance.channels[0].isOn", true))
            .Should().Throw<InvalidDeviceCommandException>().WithMessage("*declares no 'isOn'*");
    }

    private static CapabilityAvailabilityDescriptor BoostableHeater() =>
        DiscoveredDeviceDescriptors.Build(new DiscoveredWaterHeaterDevice("wh", "Heater", null, Toggle())
        {
            Boost = Toggle(),
            BoostDuration = Numeric(),
            TargetTemperature = Numeric(min: 30, max: 75),
        })!;

    [Fact]
    public void Boost_on_is_accepted_with_a_duration_in_the_same_command()
    {
        Validate(DeviceType.WaterHeater, BoostableHeater(),
            DeviceCommandValue.Toggle("waterheater.boost", true), DeviceCommandValue.Number("waterheater.boostDuration", 3600))
            .Values.Should().HaveCount(2);
    }

    [Fact]
    public void Boost_on_without_a_duration_is_refused()
    {
        Refused(DeviceType.WaterHeater, BoostableHeater(), DeviceCommandValue.Toggle("waterheater.boost", true))
            .Should().Throw<InvalidDeviceCommandException>().WithMessage("*boostDuration*");
    }

    [Fact]
    public void A_duration_alone_is_refused()
    {
        Refused(DeviceType.WaterHeater, BoostableHeater(), DeviceCommandValue.Number("waterheater.boostDuration", 3600))
            .Should().Throw<InvalidDeviceCommandException>().WithMessage("*together with*");
    }

    [Fact]
    public void A_duration_with_boost_off_is_refused()
    {
        Refused(DeviceType.WaterHeater, BoostableHeater(),
            DeviceCommandValue.Toggle("waterheater.boost", false), DeviceCommandValue.Number("waterheater.boostDuration", 3600))
            .Should().Throw<InvalidDeviceCommandException>().WithMessage("*together with*");
    }

    [Fact]
    public void Boost_off_alone_is_accepted()
    {
        Validate(DeviceType.WaterHeater, BoostableHeater(), DeviceCommandValue.Toggle("waterheater.boost", false))
            .Values.Single().BoolValue.Should().BeFalse();
    }

    [Fact]
    public void A_boost_duration_outside_the_declared_range_is_refused()
    {
        Refused(DeviceType.WaterHeater, BoostableHeater(),
            DeviceCommandValue.Toggle("waterheater.boost", true), DeviceCommandValue.Number("waterheater.boostDuration", 0))
            .Should().Throw<InvalidDeviceCommandException>();
    }

    [Fact]
    public void A_target_temperature_is_still_accepted_next_to_a_boost_or_alone()
    {
        Validate(DeviceType.WaterHeater, BoostableHeater(), DeviceCommandValue.Number("waterheater.targetTemperature", 55))
            .Values.Should().ContainSingle();
        Validate(DeviceType.WaterHeater, BoostableHeater(),
            DeviceCommandValue.Number("waterheater.targetTemperature", 55),
            DeviceCommandValue.Toggle("waterheater.boost", true), DeviceCommandValue.Number("waterheater.boostDuration", 3600))
            .Values.Should().HaveCount(3);
    }

    [Fact]
    public void A_heater_that_declares_no_duration_cannot_start_a_boost()
    {
        var heater = DiscoveredDeviceDescriptors.Build(new DiscoveredWaterHeaterDevice("wh", "Heater", null, Toggle())
        {
            Boost = Toggle(),
        })!;

        Refused(DeviceType.WaterHeater, heater,
            DeviceCommandValue.Toggle("waterheater.boost", true), DeviceCommandValue.Number("waterheater.boostDuration", 60))
            .Should().Throw<InvalidDeviceCommandException>();
    }

    [Fact]
    public void An_EV_charger_can_be_enabled_and_limited_but_not_told_its_state()
    {
        var descriptor = DiscoveredDeviceDescriptors.Build(new DiscoveredEvChargerDevice("c", "Charger", null,
            State: new DiscoveredEnumFeature("state", "State", false, ["plugged_in_charging"]),
            ChargingEnabled: Toggle(),
            MaximumChargeCurrent: Numeric(min: 6, max: 32)))!;

        Validate(DeviceType.EvCharger, descriptor, DeviceCommandValue.Toggle("evcharger.chargingEnabled", false));
        Validate(DeviceType.EvCharger, descriptor, DeviceCommandValue.Number("evcharger.maximumChargeCurrent", 16));
        Refused(DeviceType.EvCharger, descriptor, DeviceCommandValue.Number("evcharger.maximumChargeCurrent", 40))
            .Should().Throw<InvalidDeviceCommandException>();
        Refused(DeviceType.EvCharger, descriptor, DeviceCommandValue.Enum("evcharger.state", "plugged_in_charging"))
            .Should().Throw<InvalidDeviceCommandException>();
    }

    [Fact]
    public void A_camera_light_and_a_media_player_power_switch_are_commandable_and_the_brightness_is_bounded()
    {
        var camera = DiscoveredDeviceDescriptors.Build(new DiscoveredCameraDevice("cam", "Camera", null)
        {
            Light = Toggle(),
            LightBrightness = Numeric(),
        })!;
        var player = DiscoveredDeviceDescriptors.Build(new DiscoveredMediaPlayerDevice("tv", "TV", null) { IsOn = Toggle() })!;

        Validate(DeviceType.Camera, camera, DeviceCommandValue.Toggle("camera.light", true));
        Validate(DeviceType.Camera, camera, DeviceCommandValue.Number("camera.lightBrightness", 100));
        Refused(DeviceType.Camera, camera, DeviceCommandValue.Number("camera.lightBrightness", 101))
            .Should().Throw<InvalidDeviceCommandException>();
        Validate(DeviceType.MediaPlayer, player, DeviceCommandValue.Toggle("mediaplayer.isOn", false));
    }
}
