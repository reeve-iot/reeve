using AwesomeAssertions;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility.Hours;

public sealed class MeterUseTests
{
    private static readonly DateTimeOffset Midnight = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_boundary_inside_a_stored_hour_splits_it_by_time()
    {
        var use = Stored((0, 4, MeterHourMarks.None), (1, 2, MeterHourMarks.None));

        var result = use.In(At(0.75), At(1.5));

        result.NormalizedValue.Should().BeApproximately(2, 1e-9);
        result.NormalizedUnit.Should().Be("kWh");
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
        result.Measured.Should().BeTrue();
    }

    [Fact]
    public void A_window_without_any_hour_is_not_measured()
    {
        var result = Stored((0, 4, MeterHourMarks.None)).In(At(1), At(2));

        result.Measured.Should().BeFalse();
        result.Flags.Should().Equal(UsageQualityFlag.MissingSamples);
    }

    [Fact]
    public void The_marks_of_every_hour_in_the_window_are_reported_once()
    {
        var use = Stored(
            (0, 1, MeterHourMarks.Estimated), (1, 1, MeterHourMarks.CounterReset), (2, 1, MeterHourMarks.Estimated));

        use.In(At(0), At(3)).Flags.Should().Equal(UsageQualityFlag.CounterResetDetected, UsageQualityFlag.PartialEstimate);
        use.In(At(1), At(2)).Flags.Should().Equal(UsageQualityFlag.CounterResetDetected);
    }

    [Fact]
    public void A_point_of_use_belongs_to_the_window_that_starts_at_it_and_not_to_the_one_that_ends_there()
    {
        var use = MeterUse.Of(MeasurementKind.DeltaUsage, "kWh", [new UseSegment(At(1), At(1), 3, MeterHourMarks.None)]);

        use.In(At(1), At(2)).NormalizedValue.Should().Be(3);
        use.In(At(0), At(1)).Measured.Should().BeFalse();
    }

    [Fact]
    public void A_unit_nothing_converts_is_reported()
    {
        var use = MeterUse.Of(
            MeasurementKind.CumulativeCounter, "pulses", [UseSegment.OfHour(At(0), 3, MeterHourMarks.None)]);

        var result = use.In(At(0), At(1));

        result.NormalizedValue.Should().Be(3);
        result.NormalizedUnit.Should().Be("pulses");
        result.Flags.Should().Equal(UsageQualityFlag.UnsupportedConversion);
    }

    [Fact]
    public void A_meter_whose_history_is_not_filled_yet_says_so_and_uses_nothing()
    {
        var result = MeterUse.Pending(MeasurementKind.CumulativeCounter, "kWh").In(At(0), At(1));

        result.NormalizedValue.Should().Be(0);
        result.Measured.Should().BeFalse();
        result.Flags.Should().Equal(UsageQualityFlag.HistoryPending);
    }

    [Fact]
    public void A_dip_counts_nothing_raises_no_mark_and_is_the_next_baseline()
    {
        var result = Counter("kWh", (0.1, 100), (0.2, 50), (0.3, 80)).In(At(0), At(1));

        result.NormalizedValue.Should().Be(30);
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
    }

    [Fact]
    public void A_counter_that_did_not_move_is_measured_at_zero()
    {
        var result = Counter("kWh", (0.1, 100), (0.5, 100)).In(At(0), At(1));

        result.NormalizedValue.Should().Be(0);
        result.Measured.Should().BeTrue();
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
    }

    [Theory]
    [InlineData("Wh", 2000, 2, "kWh")]
    [InlineData("watt_hour", 2000, 2, "kWh")]
    [InlineData("kwh", 3, 3, "kWh")]
    [InlineData("liter", 500, 0.5, "m3")]
    [InlineData("litre", 500, 0.5, "m3")]
    [InlineData("l", 250, 0.25, "m3")]
    [InlineData("M3", 2.5, 2.5, "m3")]
    public void Counted_and_delta_units_are_converted(string unit, double raw, double expected, string normalized)
    {
        var counted = Counter(unit, (0.1, 0), (0.5, raw)).In(At(0), At(1));
        var added = Read(MeasurementKind.DeltaUsage, unit, 1, (0.5, raw)).In(At(0), At(1));

        foreach (var result in new[] { counted, added })
        {
            result.NormalizedValue.Should().BeApproximately(expected, 1e-9);
            result.NormalizedUnit.Should().Be(normalized);
            result.Flags.Should().Equal(UsageQualityFlag.Ok);
        }
    }

    [Theory]
    [InlineData("W")]
    [InlineData("watt")]
    [InlineData("Watt")]
    public void Power_is_held_until_the_next_reading(string unit)
    {
        var use = Read(MeasurementKind.InstantaneousPower, unit, 1.5, (0, 0), (1, 2000), (1.5, 0));

        use.In(At(0), At(1)).NormalizedValue.Should().Be(0);
        use.In(At(0), At(2)).NormalizedValue.Should().BeApproximately(1, 1e-9);
    }

    [Theory]
    [InlineData("kW")]
    [InlineData("Wh")]
    [InlineData("m3")]
    public void Power_in_a_unit_that_is_no_power_unit_is_zero_and_unsupported(string unit)
    {
        var result = Read(MeasurementKind.InstantaneousPower, unit, 1, (0, 1000), (0.5, 1000)).In(At(0), At(1));

        result.NormalizedValue.Should().Be(0);
        result.NormalizedUnit.Should().Be("kWh");
        result.Measured.Should().BeFalse();
        result.Flags.Should().Equal(UsageQualityFlag.UnsupportedConversion);
    }

    [Theory]
    [InlineData(MeasurementKind.InstantaneousPower, "W")]
    [InlineData(MeasurementKind.CumulativeCounter, "kWh")]
    [InlineData(MeasurementKind.DeltaUsage, "kWh")]
    public void Nothing_read_is_not_measured(MeasurementKind kind, string unit)
    {
        var result = Read(kind, unit, 1).In(At(0), At(1));

        result.Measured.Should().BeFalse();
        result.Flags.Should().Equal(UsageQualityFlag.MissingSamples);
    }

    [Fact]
    public void A_counter_reading_at_the_window_end_closes_it_and_one_at_the_start_is_only_the_baseline()
    {
        var use = Counter("kWh", (-1, 100), (0, 110), (0.5, 125), (1, 150), (2, 400));

        use.In(At(0), At(1)).NormalizedValue.Should().Be(40);
    }

    [Fact]
    public void Adjacent_windows_count_readings_tied_on_their_boundary_once()
    {
        var use = Counter("kWh", (0, 100), (1, 130), (1, 140), (2, 190));

        use.In(At(0), At(1)).NormalizedValue.Should().Be(40);
        use.In(At(1), At(2)).NormalizedValue.Should().Be(50);
        use.In(At(0), At(2)).NormalizedValue.Should().Be(90);
    }

    private static MeterUse Counter(string unit, params (double Hour, double Value)[] readings) =>
        Read(MeasurementKind.CumulativeCounter, unit, readings.Max(reading => reading.Hour), readings);

    private static MeterUse Read(
        MeasurementKind kind, string unit, double heldUntil, params (double Hour, double Value)[] readings) =>
        Profiles.Read(
            kind, unit, At(-2), At(4), At(heldUntil), readings.Select(reading => (At(reading.Hour), reading.Value)));

    private static DateTimeOffset At(double hour) => Midnight.AddHours(hour);

    private static MeterUse Stored(params (int Hour, double Use, MeterHourMarks Marks)[] hours) =>
        MeterUse.Of(
            MeasurementKind.InstantaneousPower, "W", [.. hours.Select(hour => UseSegment.OfHour(At(hour.Hour), hour.Use, hour.Marks))]);
}
