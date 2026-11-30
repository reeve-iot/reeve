using AwesomeAssertions;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class VesselCaptionTests
{
    private static ToggleControlRow Toggle(string key, string label, bool isControllable = true, bool isOn = false) =>
        new(key, label, isControllable, isOn, send: null);

    private static NumberControlRow Number(
        string key, string label, string? unit, double value, bool isControllable = true) =>
        new(key, label, isControllable, min: 0, max: 100, step: 1, unit, value, send: null);

    [Fact]
    public void Dimmable_light_captions_the_numeral_from_brightness_not_from_the_toggle()
    {
        var rows = new DeviceControlRow[]
        {
            Toggle("light.isOn", "Is on"),
            Number("light.brightness", "Brightness", unit: "%", value: 30),
        };

        var caption = VesselCaption.For(rows);

        caption.Should().NotBe("Is on", "the numeral shows brightness, not the on/off state");
        caption.Should().Be("%", "a number row with a declared unit captions with its unit");
    }

    [Fact]
    public void Dimmable_light_without_a_unit_captions_with_the_number_rows_label()
    {
        var rows = new DeviceControlRow[]
        {
            Toggle("light.isOn", "Is on"),
            Number("light.brightness", "Brightness", unit: null, value: 30),
        };

        VesselCaption.For(rows).Should().Be("Brightness");
    }

    [Fact]
    public void Blank_unit_falls_back_to_the_number_rows_label()
    {
        var rows = new DeviceControlRow[] { Number("light.brightness", "Brightness", unit: "   ", value: 30) };

        VesselCaption.For(rows).Should().Be("Brightness");
    }

    [Fact]
    public void Toggle_only_device_keeps_the_generic_Level_caption()
    {
        var rows = new DeviceControlRow[] { Toggle("switch.isOn", "Is on", isOn: true) };

        VesselCaption.For(rows).Should().Be("Level");
    }

    [Fact]
    public void No_rows_at_all_keeps_the_generic_Level_caption()
    {
        VesselCaption.For(Array.Empty<DeviceControlRow>()).Should().Be("Level");
    }

    [Fact]
    public void Enum_only_device_keeps_the_generic_Level_caption()
    {
        var rows = new DeviceControlRow[]
        {
            new EnumControlRow("fan.mode", "Mode", isControllable: true, tokens: ["low", "high"],
                currentToken: "low", isOpenEnum: false, send: null),
        };

        VesselCaption.For(rows).Should().Be("Level");
    }

    [Fact]
    public void A_read_only_number_row_does_not_caption_the_numeral()
    {
        var rows = new DeviceControlRow[]
        {
            Toggle("light.isOn", "Is on"),
            Number("sensor.power", "Power", unit: "W", value: 42, isControllable: false),
        };

        VesselCaption.For(rows).Should().Be("Level");
    }

    [Fact]
    public void The_first_controllable_number_row_wins_when_several_are_declared()
    {
        var rows = new DeviceControlRow[]
        {
            Number("light.brightness", "Brightness", unit: "%", value: 30),
            Number("light.colorTemp", "Colour temperature", unit: "K", value: 2700),
        };

        VesselCaption.For(rows).Should().Be("%");
    }

    [Fact]
    public void VesselRowOf_selects_the_same_row_the_numeral_is_seeded_from()
    {
        var brightness = Number("light.brightness", "Brightness", unit: "%", value: 30);
        var rows = new DeviceControlRow[] { Toggle("light.isOn", "Is on"), brightness };

        VesselCaption.VesselRowOf(rows).Should().BeSameAs(brightness);
        VesselCaption.VesselRowOf(new DeviceControlRow[] { Toggle("switch.isOn", "Is on") }).Should().BeNull();
    }
}
