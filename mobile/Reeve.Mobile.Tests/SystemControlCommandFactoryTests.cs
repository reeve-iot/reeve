using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Tests;

public sealed class SystemControlCommandFactoryTests
{
    private static readonly Guid DeviceId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    private static TypedDeviceSummaryResponse Device(
        string deviceType,
        CapabilityAvailabilityDescriptor? descriptor = null) =>
        new(
            DeviceId,
            "source-1",
            "Hall device",
            deviceType,
            "Online",
            null,
            "Hall",
            null,
            null,
            null,
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch,
            "Fresh",
            true,
            new EffectiveDeviceAccessResponse(DeviceId, true, true, "role", null),
            [],
            null,
            descriptor);

    private static DeviceCommandValue SingleValue(DeviceCommand? command)
    {
        command.Should().NotBeNull();
        command!.Values.Should().ContainSingle();
        return command.Values[0];
    }

    [Fact]
    public void SystemControlResponse_pins_the_verified_platform_ordinals()
    {
        ((int)SystemControlResponse.Unknown).Should().Be(0);
        ((int)SystemControlResponse.Ok).Should().Be(1);
        ((int)SystemControlResponse.Fail).Should().Be(2);
        ((int)SystemControlResponse.ChallengeAck).Should().Be(3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_boolean_action_on_a_light_commands_light_isOn(bool newState)
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("light"),
            SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.BrightnessToggleTemplateId, newState),
            channelIndex: null);

        result.ResolvedCapabilityKey.Should().Be("light.isOn");
        result.Command!.DeviceType.Should().Be(DeviceType.Light);
        var value = SingleValue(result.Command);
        value.Key.Should().Be("light.isOn");
        value.Kind.Should().Be(CapabilityKind.Toggle);
        value.BoolValue.Should().Be(newState);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_boolean_action_on_a_fan_commands_fan_isOn(bool newState)
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("fan"),
            SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, newState),
            channelIndex: null);

        result.ResolvedCapabilityKey.Should().Be("fan.isOn");
        result.Command!.DeviceType.Should().Be(DeviceType.Fan);
        SingleValue(result.Command).BoolValue.Should().Be(newState);
    }

    [Theory]
    [InlineData("switch", 1, DeviceType.Switch)]
    [InlineData("switch", 2, DeviceType.Switch)]
    [InlineData("outlet", 1, DeviceType.Outlet)]
    [InlineData("outlet", 3, DeviceType.Outlet)]
    public void A_boolean_action_on_a_gang_commands_exactly_the_gang_the_control_id_named(
        string deviceType,
        int channelIndex,
        DeviceType expectedType)
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device(deviceType),
            SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, true),
            channelIndex);

        result.ResolvedCapabilityKey.Should().Be($"{deviceType}.channels[{channelIndex}].isOn");
        result.Command!.DeviceType.Should().Be(expectedType);
        var value = SingleValue(result.Command);
        value.Key.Should().Be($"{deviceType}.channels[{channelIndex}].isOn");
        value.Kind.Should().Be(CapabilityKind.Toggle);
        value.BoolValue.Should().BeTrue();
    }

    [Theory]
    [InlineData(21.5f, 21.5d)]
    [InlineData(20.26f, 20.3d)]
    [InlineData(19.04f, 19.0d)]
    public void A_climate_float_action_commands_the_canonical_celsius_setpoint(float newValue, double expected)
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("climate"),
            SystemControlActionRequest.ForFloat(SystemControlCommandFactory.TemperatureTemplateId, newValue),
            channelIndex: null);

        result.ResolvedCapabilityKey.Should().Be("climate.targetTemperature");
        result.Command!.DeviceType.Should().Be(DeviceType.Climate);
        var value = SingleValue(result.Command);
        value.Kind.Should().Be(CapabilityKind.Number);
        value.NumberValue.Should().Be(expected);
    }

    [Fact]
    public void A_cover_float_action_commands_the_canonical_position_percent()
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("cover"),
            SystemControlActionRequest.ForFloat(SystemControlCommandFactory.PositionTemplateId, 42.4f),
            channelIndex: null);

        result.ResolvedCapabilityKey.Should().Be("cover.position");
        result.Command!.DeviceType.Should().Be(DeviceType.Cover);
        SingleValue(result.Command).NumberValue.Should().Be(42);
    }

    [Fact]
    public void For_a_lock_ON_commits_locked()
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("lock"),
            SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, newState: true),
            channelIndex: null);

        result.ResolvedCapabilityKey.Should().Be("lock.lockState");
        result.Command!.DeviceType.Should().Be(DeviceType.Lock);
        var value = SingleValue(result.Command);
        value.Kind.Should().Be(CapabilityKind.Enum);
        value.TokenValue.Should().Be("locked");
    }

    [Fact]
    public void For_a_lock_OFF_commits_unlocked()
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("lock"),
            SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, newState: false),
            channelIndex: null);

        SingleValue(result.Command).TokenValue.Should().Be("unlocked");
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("outlet")]
    public void A_gang_device_with_no_named_gang_index_is_refused_rather_than_defaulted_to_zero(string deviceType)
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device(deviceType),
            SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, true),
            channelIndex: null);

        result.Command.Should().BeNull();
        result.ResolvedCapabilityKey.Should().BeNull();
    }

    [Theory]
    [InlineData("sensor")]
    [InlineData("coordinator")]
    [InlineData("")]
    [InlineData("wormhole")]
    public void An_unknown_or_uncontrollable_device_type_yields_no_command(string deviceType)
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device(deviceType),
            SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, true),
            channelIndex: 1);

        result.Command.Should().BeNull();
        result.ResolvedCapabilityKey.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("colour_range")]
    [InlineData("brightness_template")]
    public void An_unmapped_template_id_on_a_float_action_yields_no_command(string? templateId)
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("light"),
            SystemControlActionRequest.ForFloat(templateId, 100f),
            channelIndex: null);

        result.Command.Should().BeNull();
        result.ResolvedCapabilityKey.Should().BeNull();
    }

    [Theory]
    [InlineData("light", SystemControlCommandFactory.TemperatureTemplateId)]
    [InlineData("light", SystemControlCommandFactory.PositionTemplateId)]
    [InlineData("climate", SystemControlCommandFactory.BrightnessRangeTemplateId)]
    [InlineData("cover", SystemControlCommandFactory.TemperatureTemplateId)]
    public void A_range_template_that_does_not_belong_to_the_device_type_is_refused(
        string deviceType,
        string templateId)
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device(deviceType),
            SystemControlActionRequest.ForFloat(templateId, 10f),
            channelIndex: null);

        result.Command.Should().BeNull();
        result.ResolvedCapabilityKey.Should().BeNull();
    }

    [Theory]
    [InlineData("light")]
    [InlineData("climate")]
    [InlineData("cover")]
    public void A_mode_or_command_action_has_no_canonical_mapping(string deviceType)
    {
        SystemControlCommandFactory.BuildCanonicalCommand(
            Device(deviceType),
            SystemControlActionRequest.ForMode(SystemControlCommandFactory.ToggleTemplateId, 2),
            channelIndex: null).Command.Should().BeNull();

        SystemControlCommandFactory.BuildCanonicalCommand(
            Device(deviceType),
            SystemControlActionRequest.ForCommand(SystemControlCommandFactory.ToggleTemplateId),
            channelIndex: null).Command.Should().BeNull();
    }

    [Theory]
    [InlineData("climate")]
    [InlineData("cover")]
    public void A_boolean_action_on_a_range_only_type_yields_no_command(string deviceType)
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device(deviceType),
            SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, true),
            channelIndex: null);

        result.Command.Should().BeNull();
        result.ResolvedCapabilityKey.Should().BeNull();
    }

    [Theory]
    [InlineData(0f, 0d)]
    [InlineData(1f, 0d)]
    [InlineData(127f, 50d)]
    [InlineData(128f, 50d)]
    [InlineData(255f, 100d)]
    public void A_brightness_float_action_converts_the_vendor_scale_to_canonical_percent(
        float vendorValue,
        double expectedPercent)
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("light"),
            SystemControlActionRequest.ForFloat(SystemControlCommandFactory.BrightnessRangeTemplateId, vendorValue),
            channelIndex: null);

        result.ResolvedCapabilityKey.Should().Be("light.brightness");
        var value = SingleValue(result.Command);
        value.Kind.Should().Be(CapabilityKind.Number);
        value.NumberValue.Should().Be(expectedPercent);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(255)]
    public void Brightness_round_trips_from_the_vendor_scale_and_back_within_one_percent_step(int vendorValue)
    {
        var percent = SystemControlCommandFactory.ToCanonicalBrightnessPercent(vendorValue);
        var roundTripped = SystemControlCommandFactory.ToVendorBrightness(percent);

        percent.Should().BeInRange(0, 100);
        roundTripped.Should().BeInRange(0, 255);
        Math.Abs(roundTripped - vendorValue).Should().BeLessThanOrEqualTo(2);
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(1d)]
    [InlineData(25d)]
    [InlineData(50d)]
    [InlineData(75d)]
    [InlineData(99d)]
    [InlineData(100d)]
    public void Canonical_percent_round_trips_through_the_vendor_scale_exactly(double percent)
    {
        var vendor = SystemControlCommandFactory.ToVendorBrightness(percent);
        SystemControlCommandFactory.ToCanonicalBrightnessPercent(vendor).Should().Be(percent);
    }

    [Theory]
    [InlineData(-40d, 0)]
    [InlineData(140d, 255)]
    public void The_vendor_brightness_projection_clamps_an_out_of_range_canonical_percent(
        double percent,
        int expected)
    {
        SystemControlCommandFactory.ToVendorBrightness(percent).Should().Be(expected);
    }

    [Fact]
    public void An_absent_canonical_brightness_projects_to_the_bottom_of_the_vendor_scale()
    {
        SystemControlCommandFactory.ToVendorBrightness(null).Should().Be(0);
    }

    [Fact]
    public void A_challenge_value_of_true_never_reaches_a_canonical_command()
    {

        var light = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("light"),
            SystemControlActionRequest.ForBoolean(
                SystemControlCommandFactory.BrightnessToggleTemplateId,
                newState: false,
                challengeValue: SystemControlActionRequest.ChallengeConfirmedSentinel),
            channelIndex: null);

        SingleValue(light.Command).BoolValue.Should().BeFalse();

        var doorLock = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("lock"),
            SystemControlActionRequest.ForBoolean(
                SystemControlCommandFactory.ToggleTemplateId,
                newState: false,
                challengeValue: SystemControlActionRequest.ChallengeConfirmedSentinel),
            channelIndex: null);

        SingleValue(doorLock.Command).TokenValue.Should().Be("unlocked");

        var brightness = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("light"),
            SystemControlActionRequest.ForFloat(
                SystemControlCommandFactory.BrightnessRangeTemplateId,
                newValue: 51f,
                challengeValue: SystemControlActionRequest.ChallengeConfirmedSentinel),
            channelIndex: null);

        SingleValue(brightness.Command).NumberValue.Should().Be(20);
    }

    [Fact]
    public void No_command_value_ever_carries_the_challenge_sentinel_as_a_payload()
    {
        foreach (var deviceType in new[] { "light", "fan", "lock", "switch", "outlet", "climate", "cover" })
        {
            var requests = new[]
            {
                SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, true, "true"),
                SystemControlActionRequest.ForFloat(SystemControlCommandFactory.BrightnessRangeTemplateId, 255f, "true"),
                SystemControlActionRequest.ForFloat(SystemControlCommandFactory.TemperatureTemplateId, 21f, "true"),
                SystemControlActionRequest.ForFloat(SystemControlCommandFactory.PositionTemplateId, 50f, "true"),
            };

            foreach (var request in requests)
            {
                var command = SystemControlCommandFactory
                    .BuildCanonicalCommand(Device(deviceType), request, channelIndex: 1)
                    .Command;

                foreach (var value in command?.Values ?? [])
                {
                    value.TokenValue.Should().NotBe("true");
                    value.TextValue.Should().NotBe("true");
                }
            }
        }
    }

    [Fact]
    public void A_request_reports_whether_the_platform_re_delivered_it_confirmed()
    {
        SystemControlActionRequest.ForBoolean("t", true).IsChallengeConfirmed.Should().BeFalse();
        SystemControlActionRequest.ForBoolean("t", true, "true").IsChallengeConfirmed.Should().BeTrue();
        SystemControlActionRequest.ForBoolean("t", true, "yes").IsChallengeConfirmed.Should().BeTrue();
        SystemControlActionRequest.ForFloat("t", 1f, "").IsChallengeConfirmed.Should().BeTrue();
    }

    [Theory]
    [InlineData(new[] { "light.isOn" }, true, false)]
    [InlineData(new[] { "light.brightness" }, false, true)]
    [InlineData(new[] { "light.isOn", "light.brightness" }, true, true)]
    [InlineData(new string[0], false, false)]
    public void A_ToggleRange_resolves_a_DIFFERENT_key_per_half_so_criticality_can_differ(
        string[] criticalKeys,
        bool expectPowerConfirmed,
        bool expectLevelConfirmed)
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Light,
            [
                new CapabilityAvailability(
                    "light.isOn", CapabilityKind.Toggle, true, "Power",
                    IsCritical: criticalKeys.Contains("light.isOn")),
                new CapabilityAvailability(
                    "light.brightness", CapabilityKind.Number, true, "Brightness",
                    Unit: "percent", Min: 0, Max: 100,
                    IsCritical: criticalKeys.Contains("light.brightness")),
            ]);
        var device = Device("light", descriptor);

        var critical = descriptor.Capabilities
            .Where(capability => capability.IsCritical)
            .Select(capability => capability.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var power = SystemControlCommandFactory.BuildCanonicalCommand(
            device,
            SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.BrightnessToggleTemplateId, true),
            channelIndex: null);
        var level = SystemControlCommandFactory.BuildCanonicalCommand(
            device,
            SystemControlActionRequest.ForFloat(SystemControlCommandFactory.BrightnessRangeTemplateId, 255f),
            channelIndex: null);

        power.ResolvedCapabilityKey.Should().Be("light.isOn");
        level.ResolvedCapabilityKey.Should().Be("light.brightness");
        power.ResolvedCapabilityKey.Should().NotBe(level.ResolvedCapabilityKey);

        critical.Contains(power.ResolvedCapabilityKey!).Should().Be(expectPowerConfirmed);
        critical.Contains(level.ResolvedCapabilityKey!).Should().Be(expectLevelConfirmed);
    }

    [Fact]
    public void A_refused_action_resolves_no_key_so_the_criticality_gate_cannot_be_satisfied_by_accident()
    {
        var result = SystemControlCommandFactory.BuildCanonicalCommand(
            Device("switch"),
            SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, true),
            channelIndex: null);

        result.ResolvedCapabilityKey.Should().BeNull();
        result.Command.Should().BeNull();
    }

    [Fact]
    public void The_resolved_key_matches_the_key_the_command_actually_carries()
    {
        var cases = new (string DeviceType, SystemControlActionRequest Request, int? ChannelIndex)[]
        {
            ("light", SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.BrightnessToggleTemplateId, true), null),
            ("light", SystemControlActionRequest.ForFloat(SystemControlCommandFactory.BrightnessRangeTemplateId, 128f), null),
            ("fan", SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, true), null),
            ("lock", SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, true), null),
            ("switch", SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, true), 2),
            ("outlet", SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, false), 1),
            ("climate", SystemControlActionRequest.ForFloat(SystemControlCommandFactory.TemperatureTemplateId, 19f), null),
            ("cover", SystemControlActionRequest.ForFloat(SystemControlCommandFactory.PositionTemplateId, 80f), null),
        };

        foreach (var (deviceType, request, channelIndex) in cases)
        {
            var result = SystemControlCommandFactory.BuildCanonicalCommand(
                Device(deviceType), request, channelIndex);

            result.Command.Should().NotBeNull($"{deviceType} must be commandable from the panel");
            SingleValue(result.Command).Key.Should().Be(result.ResolvedCapabilityKey);
        }
    }
}
