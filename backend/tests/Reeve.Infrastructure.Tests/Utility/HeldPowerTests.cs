using System.Globalization;
using AwesomeAssertions;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Utility.Hours;
using Reeve.Infrastructure.Utility.Hours;
using Xunit;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class HeldPowerTests
{
    private const double DayEnd = 24;

    private static readonly DateTimeOffset Midnight = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, Func<double, double>, double> DaysOfOneDevice => new()
    {
        { "nothing drawn for hours, then one hour at 2000 W", h => h is >= 8 and < 9 ? 2000 : 0, 2 },
        { "a pulse of three minutes every six hours", h => h >= 3 && h % 6 is >= 3 and < 3.05 ? 2000 : 0, 0.4 },
        { "a constant 12 W that never changes", _ => 12, 0.288 },
        { "1500 W switched on at six and never off", h => h < 6 ? 0 : 1500, 27 },
        { "a fridge at 100 W for a third of every hour and 1 W otherwise", h => h % 1 < 1 / 3.0 ? 100 : 1, 0.816 },
        { "solar production that rises and falls over twelve hours", h => h is > 6 and < 18 ? Math.Round(3000 * Math.Sin((h - 6) / 12 * Math.PI)) : 0, 22.918 },
        { "a load that differs in every reading", h => 1500 + (int)Math.Round(h * 360) % 7, 36.072 },
        { "an idle draw that flickers around a steady 2000 W", h => h is >= 8 and < 9 ? 2000 : Flicker(h), 2.01035 },
    };

    [Theory]
    [MemberData(nameof(DaysOfOneDevice))]
    public void A_day_of_readings_stored_only_on_change_bills_what_the_device_drew(string day, Func<double, double> watts, double expectedKwh)
    {
        var stored = Stored(watts, from: -48, until: DayEnd);

        var result = Usage(Held(stored, DayEnd), 0, DayEnd);

        result.NormalizedValue.Should().BeApproximately(expectedKwh, expectedKwh * 0.03, day);
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
    }

    [Fact]
    public void A_period_that_ends_at_the_jump_bills_nothing_of_the_jump()
    {
        var stored = Stored(h => h < 8 ? 0 : 2000, from: -48, until: DayEnd);

        Usage(Held(stored, DayEnd), 0, 8).NormalizedValue.Should().Be(0);
    }

    [Fact]
    public void Hours_and_tariff_windows_each_bill_what_was_drawn_in_them_and_add_up_to_the_day()
    {
        var samples = Held(Stored(h => h is >= 20 and < 23 ? 1000 : 0, from: -48, until: DayEnd), DayEnd);

        var hours = Enumerable.Range(0, 24).Select(hour => Usage(samples, hour, hour + 1).NormalizedValue).ToList();

        hours.Select(kwh => Math.Round(kwh, 6)).Should().Equal(Enumerable.Range(0, 24).Select(hour => hour is >= 20 and < 23 ? 1.0 : 0.0));
        Usage(samples, 6, 22).NormalizedValue.Should().BeApproximately(2, 1e-6);
        Usage(samples, 22, 24).NormalizedValue.Should().BeApproximately(1, 1e-6);
        hours.Sum().Should().BeApproximately(Usage(samples, 0, DayEnd).NormalizedValue, 1e-6);
    }

    [Fact]
    public void A_total_read_while_the_device_still_draws_never_falls_when_it_is_read_again()
    {
        double[] readAt = [8.5, 12, 19.9, 20.1, 23];

        var totals = readAt
            .Select(now => Usage(Held(Stored(h => h is >= 8 and < 20 ? 1000 : 0, from: -48, until: now), now), 0, DayEnd))
            .Select(usage => Math.Round(usage.NormalizedValue, 2));

        totals.Should().Equal(0.5, 4, 11.9, 12, 12);
    }

    [Fact]
    public void The_last_value_ends_where_it_is_held_to()
    {
        var samples = Held(Stored(_ => 1000, from: 0, until: 6), 6);

        Usage(samples, 0, DayEnd).NormalizedValue.Should().BeApproximately(6, 1e-9);
        Usage(samples, 7, 8).Flags.Should().Equal(UsageQualityFlag.MissingSamples);
    }

    [Fact]
    public void Nothing_is_held_when_nothing_was_read() =>
        Usage(Held([], DayEnd), 0, DayEnd).Measured.Should().BeFalse();

    private static double Flicker(double hour) => (int)Math.Round(hour * 360) % 2 == 0 ? 0.4 : 0.5;

    private static DateTimeOffset At(double hours) => Midnight.AddTicks((long)Math.Round(hours * TimeSpan.TicksPerHour));

    private static MeterUse Held(IReadOnlyList<(DateTimeOffset At, double Value)> readings, double until) =>
        Profiles.Read(MeasurementKind.InstantaneousPower, "W", At(-48), At(48), At(until), readings);

    private static UsageResult Usage(MeterUse use, double from, double to) => use.In(At(from), At(to));

    private static List<(DateTimeOffset At, double Value)> Stored(Func<double, double> watts, double from, double until)
    {
        var last = new TelemetryLastValues();
        var series = new TelemetrySeriesKey(Guid.NewGuid(), "power");
        var device = Guid.NewGuid();
        var stored = new List<(DateTimeOffset At, double Value)>();
        for (var second = (long)(from * 3600); second < until * 3600; second += 10)
        {
            var hour = second / 3600.0;
            var value = watts(hour);
            var reading = new TelemetryReading(series, device, TelemetryValueKind.Number, value.ToString("R", CultureInfo.InvariantCulture),
                value, null, null, "W", At(hour), null, ReportedByMessage: true);
            var plan = TelemetryAppendPlanner.Plan([reading], last, new HashSet<(Guid, string)>(), TimeSpan.FromMinutes(2));
            stored.AddRange(plan.Rows.Select(row => (row.Sample.RecordedAtUtc, row.Sample.NumericValue!.Value)));
            last.Advance(plan.Advances);
        }

        return stored;
    }
}
