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
    public void A_read_only_number_row_is_not_the_level()
    {
        VesselCaption.VesselRowOf([Number("sensor.power", "Power", unit: "W", value: 42, isControllable: false)]).Should().BeNull();
    }

    [Fact]
    public void The_first_controllable_number_row_wins_when_several_are_declared()
    {
        var brightness = Number("light.brightness", "Brightness", unit: "%", value: 30);

        VesselCaption.VesselRowOf([brightness, Number("light.colorTemp", "Colour temperature", unit: "K", value: 2700)])
            .Should().BeSameAs(brightness);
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
