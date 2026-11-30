using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Units;
using Reeve.PluginAuthoring.Values;

namespace Reeve.PluginAuthoring.Tests;

public sealed class LightDeviceBuilderTests
{
    private static readonly Guid _deviceId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private const string SourceId = "test-source";
    private const string FriendlyName = "Living Room Light";

    [Fact]
    public void Build_produces_LightDevice_with_IsOn_brightness_and_colorTemperature_from_mapped_inputs()
    {
        bool isOn = ToggleMap.ToBool("ON");
        int brightness = UnitConverters.VendorBrightnessToPercent(254);
        int colorTemp = UnitConverters.MiredsToKelvin(250);

        var light = CanonicalDeviceBuilder
            .Light(_deviceId, SourceId, FriendlyName)
            .IsOn(isOn)
            .WithBrightnessPercent(brightness)
            .WithColorTemperatureKelvin(colorTemp)
            .Build();

        light.Should().BeOfType<LightDevice>(
            because: "Build() must return a real LightDevice, never a dictionary or wrapper");

        light.IsOn.Should().Be(true);
        light.Brightness.Should().Be(100);
        light.ColorTemperature.Should().Be(4000);
    }

    [Fact]
    public void Build_LightDevice_is_canonical_CanonicalDevice_subtype()
    {
        var light = CanonicalDeviceBuilder
            .Light(_deviceId, SourceId, FriendlyName)
            .On()
            .Build();

        light.Should().BeAssignableTo<CanonicalDevice>(
            because: "LightDevice must be a CanonicalDevice subtype so the framework can accept it");
    }

    [Fact]
    public void On_shorthand_sets_IsOn_to_true()
    {
        var light = CanonicalDeviceBuilder.Light(_deviceId, SourceId, FriendlyName)
            .On()
            .Build();

        light.IsOn.Should().Be(true);
    }

    [Fact]
    public void Off_shorthand_sets_IsOn_to_false()
    {
        var light = CanonicalDeviceBuilder.Light(_deviceId, SourceId, FriendlyName)
            .Off()
            .Build();

        light.IsOn.Should().Be(false);
    }

    [Fact]
    public void Build_preserves_id_sourceId_and_friendlyName()
    {
        var light = CanonicalDeviceBuilder.Light(_deviceId, SourceId, FriendlyName)
            .On()
            .Build();

        light.Id.Should().Be(_deviceId);
        light.SourceId.Should().Be(SourceId);
        light.FriendlyName.Should().Be(FriendlyName);
    }

    [Fact]
    public void Online_defaults_to_true_when_not_explicitly_set()
    {
        var light = CanonicalDeviceBuilder.Light(_deviceId, SourceId, FriendlyName)
            .On()
            .Build();

        light.Online.Should().Be(true,
            because: "the builder documents that Online defaults to true");
    }

    [Fact]
    public void Offline_sets_Online_to_false()
    {
        var light = CanonicalDeviceBuilder.Light(_deviceId, SourceId, FriendlyName)
            .On()
            .Offline()
            .Build();

        light.Online.Should().Be(false);
    }

    [Fact]
    public void Build_leaves_optional_fields_null_when_not_set()
    {
        var light = CanonicalDeviceBuilder.Light(_deviceId, SourceId, FriendlyName)
            .On()
            .Build();

        light.Brightness.Should().BeNull(
            because: "Brightness was not set and should remain null rather than defaulting to a wrong value");
        light.ColorTemperature.Should().BeNull(
            because: "ColorTemperature was not set and should remain null");
        light.Color.Should().BeNull();
        light.Effect.Should().BeNull();
    }

    [Fact]
    public void Build_with_brightness_but_no_colorTemp_emits_correct_values()
    {
        int brightness = UnitConverters.VendorBrightnessToPercent(127);

        var light = CanonicalDeviceBuilder.Light(_deviceId, SourceId, FriendlyName)
            .On()
            .WithBrightnessPercent(brightness)
            .Build();

        light.IsOn.Should().Be(true);
        light.Brightness.Should().Be(50);
        light.ColorTemperature.Should().BeNull();
    }

    [Fact]
    public void Build_with_zero_brightness_from_vendor_0_equals_0_percent()
    {
        int brightness = UnitConverters.VendorBrightnessToPercent(0);

        var light = CanonicalDeviceBuilder.Light(_deviceId, SourceId, FriendlyName)
            .Off()
            .WithBrightnessPercent(brightness)
            .Build();

        light.Brightness.Should().Be(0,
            because: "vendor brightness 0 converts to 0 percent");
    }

    [Fact]
    public void Build_preserves_LastUpdateUtc_when_set()
    {
        var ts = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        var light = CanonicalDeviceBuilder.Light(_deviceId, SourceId, FriendlyName)
            .On()
            .LastUpdated(ts)
            .Build();

        light.LastUpdateUtc.Should().Be(ts);
    }

    [Fact]
    public void Effect_speed_reaches_the_built_device()
    {
        var light = CanonicalDeviceBuilder.Light(_deviceId, SourceId, FriendlyName)
            .On()
            .WithEffectSpeedPercent(30)
            .Build();

        light.EffectSpeed.Should().Be(30);
    }

    [Fact]
    public void Music_mode_and_music_effect_reach_the_built_device()
    {
        var light = CanonicalDeviceBuilder.Light(_deviceId, SourceId, FriendlyName)
            .On()
            .WithMusicMode(true)
            .WithMusicEffect("pulse")
            .Build();

        light.MusicMode.Should().BeTrue();
        light.MusicEffect.Should().Be("pulse");
    }
}
