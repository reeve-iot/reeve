using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Building;

namespace Reeve.PluginAuthoring.Tests.Building;

public sealed class CapabilityAvailabilityBuilderTests
{
    [Fact]
    public void Light_with_isOn_brightness_color_lists_exactly_those_and_omits_colorTemperature()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.brightness", controllable: true)
            .Color("light.color", controllable: true)
            .Build();

        descriptor.DeviceType.Should().Be(DeviceType.Light);

        descriptor.Capabilities.Select(c => c.Key)
            .Should().Equal(new[] { "light.isOn", "light.brightness", "light.color" },
                because: "presence is inclusion, in declaration order; an undeclared capability never appears");

        descriptor.Capabilities.Should().NotContain(c => c.Key == "light.colorTemperature",
            because: "this bulb has no tunable white — proving the descriptor declares partial capabilities");
    }

    [Fact]
    public void Switch_without_backlight_omits_it_but_with_backlight_includes_it()
    {
        var withoutBacklight = CanonicalAvailability.For(DeviceType.Switch)
            .Channels("switch.channels", controllable: true, [new ChannelDeclaration(0, null, "Default")])
            .Build();

        var withBacklight = CanonicalAvailability.For(DeviceType.Switch)
            .Channels("switch.channels", controllable: true, [new ChannelDeclaration(0, null, "Default")])
            .Toggle("switch.backlight", controllable: true)
            .Build();

        withoutBacklight.Capabilities.Should().NotContain(c => c.Key == "switch.backlight",
            because: "a switch whose plugin does not declare a backlight gets no backlight control");
        withBacklight.Capabilities.Should().ContainSingle(c => c.Key == "switch.backlight",
            because: "presence of the declaration is what surfaces the control");
    }

    [Fact]
    public void Controllability_is_recorded_per_capability()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Outlet)
            .Channels("outlet.channels", controllable: true, [new ChannelDeclaration(0, null, "Default")])
            .Number("outlet.power.power", controllable: false)
            .Build();

        descriptor.Capabilities.Single(c => c.Key == "outlet.channels").Controllable.Should().BeTrue();
        descriptor.Capabilities.Single(c => c.Key == "outlet.power.power").Controllable.Should().BeFalse(
            because: "a power reading is a read-only metric, not a command target");
    }

    [Fact]
    public void Lock_lockState_enum_carries_the_instance_canonical_token_subset()
    {
        var instanceTokens = new[] { LockStateTokens.Locked, LockStateTokens.Unlocked, LockStateTokens.Jammed };

        var descriptor = CanonicalAvailability.For(DeviceType.Lock)
            .Enum("lock.lockState", controllable: true, instanceTokens)
            .Build();

        var lockState = descriptor.Capabilities.Single(c => c.Key == "lock.lockState");
        lockState.Kind.Should().Be(CapabilityKind.Enum);

        lockState.AllowedTokens.Should().Equal(instanceTokens,
            because: "the descriptor declares the subset THIS device accepts, not the full canonical set");
        lockState.AllowedTokens.Should().NotContain(LockStateTokens.Unknown,
            because: "this lock does not report 'unknown', so it must be absent from the instance domain");

        var tokens = lockState.AllowedTokens!;
        tokens.All(t => string.Equals(t, t.ToLowerInvariant(), StringComparison.Ordinal)).Should().BeTrue(
            because: "canonical tokens are lower-case contract constants, never upper-case vendor wire tokens");
        tokens.Should().NotContain(new[] { "LOCK", "UNLOCK" },
            because: "vendor wire tokens must never appear in the canonical instance domain");
    }

    [Fact]
    public void Enum_preserves_declaration_order_and_deduplicates_repeated_tokens()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Lock)
            .Enum("lock.lockState", controllable: true,
                new[] { LockStateTokens.Unlocked, LockStateTokens.Locked, LockStateTokens.Unlocked })
            .Build();

        descriptor.Capabilities.Single(c => c.Key == "lock.lockState").AllowedTokens
            .Should().Equal(new[] { LockStateTokens.Unlocked, LockStateTokens.Locked },
                because: "the instance domain keeps declaration order and drops a duplicate token");
    }

    [Fact]
    public void Outlet_power_metrics_take_canonical_unit_from_catalog()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Outlet)
            .Channels("outlet.channels", controllable: true, [new ChannelDeclaration(0, null, "Default")])
            .Number("outlet.power.power", controllable: false)
            .Number("outlet.power.energy", controllable: false)
            .Number("outlet.power.voltage", controllable: false)
            .Number("outlet.power.current", controllable: false)
            .Build();

        descriptor.Capabilities.Single(c => c.Key == "outlet.power.power").Unit.Should().Be(CanonicalUnits.Watt);
        descriptor.Capabilities.Single(c => c.Key == "outlet.power.energy").Unit.Should().Be(CanonicalUnits.WattHour);
        descriptor.Capabilities.Single(c => c.Key == "outlet.power.voltage").Unit.Should().Be(CanonicalUnits.Volt);
        descriptor.Capabilities.Single(c => c.Key == "outlet.power.current").Unit.Should().Be(CanonicalUnits.Ampere);
    }

    [Fact]
    public void Number_records_instance_min_max_step_and_catalog_unit_together()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.brightness", controllable: true, min: 10d, max: 100d, step: 5d)
            .Build();

        var brightness = descriptor.Capabilities.Single(c => c.Key == "light.brightness");
        brightness.Unit.Should().Be(CanonicalUnits.Percent, because: "the unit is the catalog's, percent");
        brightness.Min.Should().Be(10d);
        brightness.Max.Should().Be(100d);
        brightness.Step.Should().Be(5d);
    }

    [Fact]
    public void Number_leaves_min_max_step_null_when_not_narrowed()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Sensor)
            .Number("sensor.temperature", controllable: false)
            .Build();

        var temperature = descriptor.Capabilities.Single(c => c.Key == "sensor.temperature");
        temperature.Unit.Should().Be(CanonicalUnits.Celsius);
        temperature.Min.Should().BeNull();
        temperature.Max.Should().BeNull();
        temperature.Step.Should().BeNull();
    }

    [Fact]
    public void Number_drops_a_range_that_escapes_the_catalog_canonical_range()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Light)
            .Number("light.brightness", controllable: true, min: 0d, max: 254d, step: 1d)
            .Build();

        var brightness = descriptor.Capabilities.Single(c => c.Key == "light.brightness");
        brightness.Unit.Should().Be(CanonicalUnits.Percent);
        brightness.Min.Should().BeNull("254 escapes the catalog max (100), so the non-canonical range is dropped");
        brightness.Max.Should().BeNull();
        brightness.Step.Should().BeNull();
    }

    [Fact]
    public void Channels_with_labels_carries_per_channel_labels()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Switch)
            .Channels("switch.channels", controllable: true,
                new[] { new ChannelDeclaration(0, "left", "Left"), new ChannelDeclaration(1, "right", "Right") })
            .Build();

        var channels = descriptor.Capabilities.Single(c => c.Key == "switch.channels");
        channels.Kind.Should().Be(CapabilityKind.Channel);
        channels.ChannelLabels.Should().Equal(
            new[] { new ChannelLabel(0, "Left"), new ChannelLabel(1, "Right") },
            "per-channel labels are recorded in order so a renderer can title each gang");
    }

    [Fact]
    public void Channels_rejects_empty_label_and_declaration_lists()
    {
        var builder = CanonicalAvailability.For(DeviceType.Switch);
        var emptyLabels = Array.Empty<ChannelLabel>();
        var emptyDeclarations = Array.Empty<ChannelDeclaration>();

        var labelsAction = () => builder.Channels("switch.channels", controllable: true, emptyLabels);
        var declarationsAction = () => builder.Channels("switch.channels", controllable: true, emptyDeclarations);

        labelsAction.Should().Throw<ArgumentException>().WithParameterName("labels");
        declarationsAction.Should().Throw<ArgumentException>().WithParameterName("channels");
    }

    [Fact]
    public void Channels_with_non_empty_labels_carries_channel_labels_only()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Switch)
            .Channels("switch.channels", controllable: true,
                new[] { new ChannelLabel(0, "Left"), new ChannelLabel(1, "Right") })
            .Build();

        var channel = descriptor.Capabilities.Single(c => c.Key == "switch.channels");
        channel.ChannelLabels.Should().NotBeNull();
        channel.ChannelLabels.Should().Equal(
            new[] { new ChannelLabel(0, "Left"), new ChannelLabel(1, "Right") });
        channel.Channels.Should().BeNull(because: "ChannelLabel overload does not populate Channels");
    }

    [Fact]
    public void Channels_with_declarations_carries_both_labels_and_channel_declarations()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Switch)
            .Channels("switch.channels", controllable: true,
                new[] {
                    new ChannelDeclaration(0, "left-gangs", "Left"),
                    new ChannelDeclaration(1, "right-gang", "Right")
                })
            .Build();

        var channel = descriptor.Capabilities.Single(c => c.Key == "switch.channels");
        channel.ChannelLabels.Should().Equal(
            new[] { new ChannelLabel(0, "Left"), new ChannelLabel(1, "Right") });
        channel.Channels.Should().NotBeNull();
        channel.Channels.Should().HaveCount(2);
        channel.Channels.Should().Equal(
            new[] {
                new ChannelDeclaration(0, "left-gangs", "Left"),
                new ChannelDeclaration(1, "right-gang", "Right")
            });
    }

    [Fact]
    public void Effect_emits_an_OpenEnum_entry_with_unvalidated_device_effect_strings()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .OpenEnum("light.effect", controllable: true, new[] { "rainbow", "pulse", "colorloop" })
            .Build();

        var effect = descriptor.Capabilities.Single(c => c.Key == "light.effect");
        effect.Kind.Should().Be(CapabilityKind.OpenEnum, because: "light.effect is an OpenEnum capability");
        effect.AllowedTokens.Should().Equal(
            new[] { "rainbow", "pulse", "colorloop" },
            because: "the effect names are carried verbatim in AllowedTokens — per-instance option list");
    }

    [Fact]
    public void Effect_does_NOT_validate_tokens_against_any_canonical_set()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Light)
            .OpenEnum("light.effect", controllable: true, new[] { "WILD_Effect_42", "FX-∞" })
            .Build();

        var descriptor = act.Should().NotThrow(
            because: "effects are free device strings — Effect performs NO catalog-subset validation").Subject;
        descriptor.Capabilities.Single(c => c.Key == "light.effect").AllowedTokens
            .Should().Equal(new[] { "WILD_Effect_42", "FX-∞" });
    }

    [Fact]
    public void Effect_preserves_order_and_deduplicates()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Light)
            .OpenEnum("light.effect", controllable: true, new[] { "pulse", "rainbow", "pulse" })
            .Build();

        descriptor.Capabilities.Single(c => c.Key == "light.effect").AllowedTokens
            .Should().Equal(new[] { "pulse", "rainbow" },
                because: "the effect list keeps declaration order and drops a duplicate, like the Enum path");
    }

    [Fact]
    public void Effect_with_empty_list_carries_no_tokens()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Light)
            .OpenEnum("light.effect", controllable: true, Array.Empty<string>())
            .Build();

        var effect = descriptor.Capabilities.Single(c => c.Key == "light.effect");
        effect.Kind.Should().Be(CapabilityKind.OpenEnum, because: "light.effect is now OpenEnum");
        effect.AllowedTokens.Should().BeNull(
            because: "an empty option list carries no AllowedTokens");
    }

    [Fact]
    public void Effect_on_a_non_OpenEnum_key_throws_kind_mismatch()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Light)
            .OpenEnum("light.isOn", controllable: true, new[] { "rainbow" });

        act.Should().Throw<ArgumentException>(
            because: "Effect targets an OpenEnum capability; light.isOn is a Toggle — the kind check still applies");
    }

    [Fact]
    public void OpenEnum_method_declares_fan_presetMode()
    {
        var descriptor = CanonicalAvailability.For(DeviceType.Fan)
            .Toggle("fan.isOn", controllable: true)
            .OpenEnum("fan.presetMode", controllable: true, new[] { "auto", "eco", "boost" })
            .Build();

        var preset = descriptor.Capabilities.Single(c => c.Key == "fan.presetMode");
        preset.Kind.Should().Be(CapabilityKind.OpenEnum);
        preset.AllowedTokens.Should().Equal(new[] { "auto", "eco", "boost" },
            because: "driver-supplied preset names are carried verbatim");
    }

    [Fact]
    public void Unknown_key_throws()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.notARealCapability", controllable: true);

        act.Should().Throw<ArgumentException>(
            because: "a key absent from the catalog can never be a canonical capability of this type");
    }

    [Fact]
    public void Key_from_another_device_type_throws()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Light)
            .Enum("lock.lockState", controllable: true, new[] { LockStateTokens.Locked });

        act.Should().Throw<ArgumentException>(
            because: "the descriptor may only declare keys the catalog defines for THIS device type");
    }

    [Fact]
    public void Kind_mismatch_throws_enum_on_a_number_key()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Light)
            .Enum("light.brightness", controllable: true, new[] { "anything" });

        act.Should().Throw<ArgumentException>(
            because: "declaring a Number capability with the Enum method is a catalog kind mismatch");
    }

    [Fact]
    public void Kind_mismatch_throws_number_on_a_toggle_key()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Light)
            .Number("light.isOn", controllable: true);

        act.Should().Throw<ArgumentException>(
            because: "light.isOn is a Toggle in the catalog, not a Number");
    }

    [Fact]
    public void Non_subset_enum_token_throws()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Lock)
            .Enum("lock.lockState", controllable: true, new[] { LockStateTokens.Locked, "frozen" });

        act.Should().Throw<ArgumentException>(
            because: "the instance allowed-tokens must be a SUBSET of the canonical token set");
    }

    [Fact]
    public void Vendor_token_as_enum_value_throws()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Lock)
            .Enum("lock.lockState", controllable: true, new[] { "LOCK", "UNLOCK" });

        act.Should().Throw<ArgumentException>(
            because: "vendor wire tokens are never a canonical subset — they must be mapped before declaration");
    }

    [Fact]
    public void Empty_enum_token_set_throws()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Lock)
            .Enum("lock.lockState", controllable: true, Array.Empty<string>());

        act.Should().Throw<ArgumentException>(
            because: "an Enum capability must declare at least one accepted token");
    }

    [Fact]
    public void Duplicate_key_throws()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Toggle("light.isOn", controllable: true);

        act.Should().Throw<ArgumentException>(
            because: "each capability key may appear at most once in a descriptor");
    }

    [Fact]
    public void Number_with_min_greater_than_max_throws()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Light)
            .Number("light.brightness", controllable: true, min: 90d, max: 10d);

        act.Should().Throw<ArgumentOutOfRangeException>(
            because: "an inverted instance range is a programming error caught at declaration");
    }

    [Fact]
    public void Unknown_device_type_throws()
    {
        var act = () => CanonicalAvailability.For(DeviceType.Unknown);

        act.Should().Throw<ArgumentException>(
            because: "Unknown has no catalog entry; a descriptor can only be built for a real device type");
    }
}
