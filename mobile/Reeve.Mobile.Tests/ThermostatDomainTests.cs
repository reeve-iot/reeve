using AwesomeAssertions;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class ThermostatDomainTests
{
    private static NumberControlRow Row(double? min, double? max, string? unit, double value) =>
        new("thermostat.targetTemperature", "Target", isControllable: true, min, max, step: null, unit, value, send: null);

    [Fact]
    public void A_temperature_with_no_declared_domain_gets_a_comfort_band_not_zero_to_a_hundred()
    {
        var row = Row(min: null, max: null, unit: "celsius", value: 21);

        row.HasRange.Should().BeTrue("a domain we can infer from the unit still beats a free text box");
        row.Minimum.Should().Be(10);
        row.Maximum.Should().Be(30);
        row.HasDeclaredRange.Should().BeFalse("the device did not declare this — callers must be able to tell");
    }

    [Fact]
    public void A_declared_domain_always_wins()
    {
        var row = Row(min: 15, max: 30, unit: "celsius", value: 21);

        row.Minimum.Should().Be(15);
        row.Maximum.Should().Be(30);
        row.HasDeclaredRange.Should().BeTrue();
    }

    [Theory]
    [InlineData(5d, 5d, 30d)]
    [InlineData(34.2d, 10d, 35d)]
    public void An_assumed_domain_widens_rather_than_hiding_the_real_reading(double value, double expectedMin, double expectedMax)
    {
        var row = Row(min: null, max: null, unit: "celsius", value);

        row.Minimum.Should().Be(expectedMin);
        row.Maximum.Should().Be(expectedMax);
        row.Value.Should().Be(value, "the reading itself is never altered to fit an assumption");
    }

    [Fact]
    public void An_unknown_unit_keeps_the_free_numeric_entry()
    {
        var row = Row(min: null, max: null, unit: "parts_per_million", value: 412);

        row.HasRange.Should().BeFalse();
        row.ShowEntry.Should().BeTrue();
    }

    [Fact]
    public void The_step_chips_on_a_thermostat_are_temperatures()
    {
        var stops = LevelStop.For(Row(min: null, max: null, unit: "celsius", value: 21));

        stops.Select(s => s.Label).Should().Equal("10\u00a0°C", "15\u00a0°C", "20\u00a0°C", "25\u00a0°C", "30\u00a0°C");
    }

    [Fact]
    public void A_chip_dispatches_the_temperature_it_advertises()
    {
        var row = Row(min: null, max: null, unit: "celsius", value: 21);
        var stops = LevelStop.For(row);

        foreach (var stop in stops)
        {
            var dispatched = row.Minimum + (stop.Fraction * (row.Maximum - row.Minimum));
            stop.Label.Should().Be($"{dispatched}\u00a0°C");
        }
    }

    [Fact]
    public void A_dimmer_keeps_its_percentage_chips()
    {
        var stops = LevelStop.For(Row(min: 0, max: 100, unit: "percent", value: 40));

        stops.Select(s => s.Fraction).Should().Equal(0.01, 0.25, 0.40, 0.70, 1.0);
    }

    [Fact]
    public void A_vessel_with_no_row_still_offers_the_dimmer_chips()
    {
        LevelStop.For(null).Should().HaveCount(5);
    }

    [Fact]
    public void A_domain_too_narrow_for_five_distinct_setpoints_does_not_repeat_a_chip()
    {
        var stops = LevelStop.For(Row(min: 20, max: 22, unit: "celsius", value: 21));

        stops.Select(s => s.Label).Should().OnlyHaveUniqueItems();
        stops.Select(s => s.Fraction).Should().BeInAscendingOrder();
    }

    [Fact]
    public void The_vessel_caption_is_the_display_unit_not_the_canonical_token()
    {
        VesselCaption.Describe(Row(min: null, max: null, unit: "celsius", value: 21)).Should().Be("°C");
        VesselCaption.Describe(Row(min: 0, max: 100, unit: "percent", value: 40)).Should().Be("%");
    }

    [Fact]
    public void A_unitless_row_still_falls_back_to_its_label()
    {
        VesselCaption.Describe(Row(min: 0, max: 10, unit: null, value: 3)).Should().Be("Target");
    }
}
