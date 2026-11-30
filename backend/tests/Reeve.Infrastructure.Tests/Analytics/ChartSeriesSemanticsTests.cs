using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Analytics;

namespace Reeve.Infrastructure.Tests.Analytics;

public sealed class ChartSeriesSemanticsTests
{
    private static readonly DateTimeOffset End = new(2026, 3, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_series_is_held_to_the_window_end_when_the_device_reported_after_it()
    {
        ChartSeriesSemantics.HeldUntil("celsius", End.AddMinutes(1), End, heldNow: true, lastStoredUtc: null).Should().Be(End);
    }

    [Fact]
    public void A_series_is_held_only_to_the_last_report_when_that_is_earlier_than_the_window_end()
    {
        ChartSeriesSemantics.HeldUntil("celsius", End.AddHours(-10), End, heldNow: true, lastStoredUtc: null).Should().Be(End.AddHours(-10));
    }

    [Fact]
    public void Nothing_is_held_when_the_last_report_is_unknown()
    {
        ChartSeriesSemantics.HeldUntil("celsius", null, End, heldNow: true, lastStoredUtc: null).Should().BeNull();
    }

    [Fact]
    public void A_value_the_device_no_longer_holds_ends_at_its_last_stored_reading_not_at_the_last_report()
    {
        ChartSeriesSemantics.HeldUntil("kelvin", End, End, heldNow: false, lastStoredUtc: End.AddHours(-5))
            .Should().Be(End.AddHours(-5));
        ChartSeriesSemantics.HeldUntil("kelvin", End, End, heldNow: false, lastStoredUtc: null).Should().BeNull();
    }

    [Fact]
    public void A_value_last_stored_before_the_window_and_no_longer_held_is_not_carried_in()
    {
        var start = End.AddHours(-24);
        var held = ChartSeriesSemantics.HeldUntil("kelvin", End, End, heldNow: false, lastStoredUtc: start.AddHours(-2));

        ChartSeriesSemantics.CarryIn(2700, held, start).Should().BeNull();
    }

    [Theory]
    [InlineData("light.isOn")]
    [InlineData("light.color")]
    [InlineData("light.effect")]
    [InlineData("switch.channels[0].isOn")]
    [InlineData("linkquality")]
    public void A_toggle_a_colour_a_token_a_channel_gang_or_an_undeclared_key_is_not_charted(string key)
    {
        ChartSeriesSemantics.NumberDescriptor(key).Should().BeNull();
    }

    [Theory]
    [InlineData("watt_hour")]
    [InlineData("kilowatt_hour")]
    [InlineData("kWh")]
    [InlineData("Wh")]
    public void A_cumulative_counter_is_not_held_whichever_way_its_unit_is_spelled(string unit)
    {
        ChartSeriesSemantics.IsCounterUnit(unit).Should().BeTrue();
        ChartSeriesSemantics.HeldUntil(unit, End, End, heldNow: true, lastStoredUtc: End).Should().BeNull();
    }

    [Theory]
    [InlineData("watt")]
    [InlineData("celsius")]
    [InlineData("cubic_meter")]
    [InlineData(null)]
    public void A_series_that_is_not_measured_in_energy_is_not_a_counter(string? unit)
    {
        ChartSeriesSemantics.IsCounterUnit(unit).Should().BeFalse();
        ChartSeriesSemantics.WattHoursPerUnit(unit).Should().BeNull();
    }

    [Fact]
    public void Every_spelling_of_an_energy_unit_converts_to_the_same_watt_hours()
    {
        ChartSeriesSemantics.WattHoursPerUnit("kWh").Should().Be(ChartSeriesSemantics.WattHoursPerUnit("kilowatt_hour"));
        ChartSeriesSemantics.WattHoursPerUnit("Wh").Should().Be(ChartSeriesSemantics.WattHoursPerUnit("watt_hour"));
        ChartSeriesSemantics.WattHoursPerUnit("kWh").Should().Be(1000 * ChartSeriesSemantics.WattHoursPerUnit("Wh"));
    }

    [Fact]
    public void A_value_is_carried_in_at_the_window_start_when_the_device_was_heard_inside_or_after_the_window()
    {
        var start = End.AddHours(-24);

        ChartSeriesSemantics.CarryIn(21.0, End.AddHours(-3), start).Should().Be(new ChartDataPoint(start, 21.0));
    }

    [Fact]
    public void No_value_is_carried_in_when_the_device_was_last_heard_before_the_window_or_never()
    {
        var start = End.AddHours(-24);

        ChartSeriesSemantics.CarryIn(21.0, start.AddMinutes(-1), start).Should().BeNull();
        ChartSeriesSemantics.CarryIn(21.0, null, start).Should().BeNull();
    }
}
