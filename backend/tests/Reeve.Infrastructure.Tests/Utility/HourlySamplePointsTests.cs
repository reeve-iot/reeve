using AwesomeAssertions;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Utility;
using Xunit;

namespace Reeve.Infrastructure.Tests.Utility;

public class HourlySamplePointsTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(10);
    private static readonly double[] HourlyPower = [1000, 3000, 500, 2000, 4000, 1500];

    [Fact]
    public void DeltaHours_PriceAnHourAlignedWindowLikeTheRawSamples()
    {
        var raw = Sampled(DeltaValue);

        var hourly = Hourly(MeasurementKind.DeltaUsage, raw);

        Use(hourly, MeasurementKind.DeltaUsage, At(2), At(5))
            .Should().Be(Use(raw, MeasurementKind.DeltaUsage, At(2), At(5)));
    }

    [Fact]
    public void CounterHours_PriceAnHourAlignedWindowLikeTheRawSamples()
    {
        var raw = Sampled(CounterValue);

        var hourly = Hourly(MeasurementKind.CumulativeCounter, raw);

        Use(hourly, MeasurementKind.CumulativeCounter, At(2), At(5))
            .Should().BeApproximately(Use(raw, MeasurementKind.CumulativeCounter, At(2), At(5)), 1e-9);
    }

    [Fact]
    public void PowerHours_IntegrateEveryHourOfTheWindowAtItsAveragePower()
    {
        var hourly = Hourly(MeasurementKind.InstantaneousPower, Sampled(StepPower));

        Use(hourly, MeasurementKind.InstantaneousPower, At(2), At(5))
            .Should().BeApproximately((HourlyPower[2] + HourlyPower[3] + HourlyPower[4]) / 1000.0, 1e-6);
    }

    [Fact]
    public void PowerHours_PriceAnHourUnalignedWindowByItsOverlapWithEachHour()
    {
        var hourly = Hourly(MeasurementKind.InstantaneousPower, Sampled(StepPower));
        var overlap = 43 / 60.0;

        Use(hourly, MeasurementKind.InstantaneousPower, At(2).AddMinutes(17), At(5).AddMinutes(43))
            .Should().BeApproximately((overlap * HourlyPower[2] + HourlyPower[3] + HourlyPower[4] + overlap * HourlyPower[5]) / 1000.0, 1e-6);
    }

    [Fact]
    public void PowerHours_SplitAtAHalfHourBoundary_PriceEachSideByItsHalfOfTheHour()
    {
        var hourly = Hourly(MeasurementKind.InstantaneousPower, Sampled(StepPower));
        var boundary = At(3).AddMinutes(30);

        Use(hourly, MeasurementKind.InstantaneousPower, At(2), boundary)
            .Should().BeApproximately((HourlyPower[2] + HourlyPower[3] / 2) / 1000.0, 1e-6);
        Use(hourly, MeasurementKind.InstantaneousPower, boundary, At(5))
            .Should().BeApproximately((HourlyPower[3] / 2 + HourlyPower[4]) / 1000.0, 1e-6);
    }

    [Fact]
    public void PowerHours_AcrossHoursWithoutARow_AreJoinedByALineAndMarkedAsAnEstimate()
    {
        var hourly = HourlySamplePoints.Of(MeasurementKind.InstantaneousPower, [PowerHour(0, 1000), PowerHour(4, 3000)]).ToList();

        var result = ConsumptionCalculator.Calculate(hourly, MeasurementKind.InstantaneousPower, "W");

        result.NormalizedValue.Should().BeApproximately(1 + 3 * 2 + 3, 1e-6);
        result.Flags.Should().Equal(UsageQualityFlag.SparseSamples, UsageQualityFlag.PartialEstimate);
    }

    [Fact]
    public void PowerHours_WhoseLastReadingIsKnown_HoldItAcrossTheHoursWithoutARow()
    {
        var lastReadings = new Dictionary<DateTimeOffset, double> { [At(0)] = 200 };
        var hourly = HourlySamplePoints.Of(MeasurementKind.InstantaneousPower, [PowerHour(0, 1000), PowerHour(4, 3000)], lastReadings).ToList();

        var result = ConsumptionCalculator.Calculate(hourly, MeasurementKind.InstantaneousPower, "W");

        result.NormalizedValue.Should().BeApproximately(1 + 3 * 0.2 + 3, 1e-6);
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
    }

    [Theory]
    [InlineData(MeasurementKind.DeltaUsage)]
    [InlineData(MeasurementKind.CumulativeCounter)]
    public void UseHours_SplitAtAHalfHourBoundary_GoWholeToTheWindowTheHourEndsIn(MeasurementKind kind)
    {
        var raw = Sampled(kind == MeasurementKind.DeltaUsage ? DeltaValue : CounterValue);
        var hourly = Hourly(kind, raw);
        var boundary = At(3).AddMinutes(30);
        var hourUse = Use(raw, kind, At(2), At(3));

        Use(hourly, kind, At(2), boundary).Should().BeApproximately(hourUse, 1e-9);
        Use(hourly, kind, boundary, At(5)).Should().BeApproximately(2 * hourUse, 1e-9);
    }

    [Theory]
    [InlineData(MeasurementKind.DeltaUsage)]
    [InlineData(MeasurementKind.CumulativeCounter)]
    [InlineData(MeasurementKind.InstantaneousPower)]
    public void Stitch_JoinsTheRawHeadTheAggregatedHoursAndTheRawTailWithoutGapOrOverlap(MeasurementKind kind)
    {
        var raw = Sampled(kind switch
        {
            MeasurementKind.DeltaUsage => DeltaValue,
            MeasurementKind.CumulativeCounter => CounterValue,
            _ => _ => 1200
        });
        var from = At(1).AddMinutes(20);
        var to = At(5).AddMinutes(40);
        var head = RawRead(raw, kind, from, At(2));
        var tail = kind == MeasurementKind.CumulativeCounter
            ? raw.Where(s => s.RecordedAtUtc > At(5) && s.RecordedAtUtc <= to)
            : raw.Where(s => s.RecordedAtUtc >= At(5) && s.RecordedAtUtc < to);
        var hours = Aggregate(raw).Where(row => row.Bucket >= At(2) && row.Bucket < At(5));

        var stitched = HourlySamplePoints.Stitch(head, kind, hours, tail);

        stitched.Select(s => s.RecordedAtUtc).Should().BeInAscendingOrder();
        Use(stitched, kind, from, to).Should().BeApproximately(Use(RawRead(raw, kind, from, to), kind, from, to), 1e-6);
    }

    [Theory]
    [InlineData("2026-03-01T10:00:00Z", "2026-03-01T10:00:00Z")]
    [InlineData("2026-03-01T10:00:00.001Z", "2026-03-01T11:00:00Z")]
    [InlineData("2026-03-01T10:30:00+05:30", "2026-03-01T05:00:00Z")]
    [InlineData("2026-03-01T10:15:00+05:30", "2026-03-01T05:00:00Z")]
    public void FirstHourAtOrAfter_IsTheNextWholeUtcHour(string at, string expected)
    {
        HourlySamplePoints.FirstHourAtOrAfter(DateTimeOffset.Parse(at)).Should().Be(DateTimeOffset.Parse(expected));
    }

    private static DeviceTelemetryHourlyRow PowerHour(int hour, double average) => new() { Bucket = At(hour), Avg = average, Count = 1 };

    private static DateTimeOffset At(int hour) => Start.AddHours(hour);

    private static double DeltaValue(DateTimeOffset t) => 1 + t.Minute / 10;

    private static double CounterValue(DateTimeOffset t) => 100 + (t - Start).TotalMinutes * 0.5;

    private static double StepPower(DateTimeOffset t) => HourlyPower[(int)(t - Start).TotalHours];

    private static List<SamplePoint> Sampled(Func<DateTimeOffset, double> value)
    {
        var samples = new List<SamplePoint>();
        for (var t = Start; t < At(HourlyPower.Length); t += Step)
            samples.Add(new SamplePoint(t, value(t)));
        return samples;
    }

    private static List<SamplePoint> Hourly(MeasurementKind kind, IEnumerable<SamplePoint> raw) =>
        HourlySamplePoints.Of(kind, Aggregate(raw)).ToList();

    private static List<DeviceTelemetryHourlyRow> Aggregate(IEnumerable<SamplePoint> raw) => raw
        .GroupBy(s => Start.AddHours(Math.Floor((s.RecordedAtUtc - Start).TotalHours)))
        .Select(hour => new DeviceTelemetryHourlyRow
        {
            Bucket = hour.Key,
            Min = hour.Min(s => s.NumericValue),
            Avg = hour.Average(s => s.NumericValue),
            Max = hour.Max(s => s.NumericValue),
            Sum = hour.Sum(s => s.NumericValue),
            Count = hour.Count()
        })
        .OrderBy(row => row.Bucket)
        .ToList();

    private static IReadOnlyList<SamplePoint> RawRead(IReadOnlyList<SamplePoint> raw, MeasurementKind kind, DateTimeOffset from, DateTimeOffset to) =>
        kind == MeasurementKind.CumulativeCounter
            ? SampleSlicingHelper.SliceCounter(raw, from, to)
            : SampleSlicingHelper.SliceSamples(raw, from, to);

    private static double Use(IReadOnlyList<SamplePoint> samples, MeasurementKind kind, DateTimeOffset from, DateTimeOffset to)
    {
        var unit = kind == MeasurementKind.InstantaneousPower ? "W" : "kWh";
        return ConsumptionCalculator.Calculate(SampleSlicingHelper.Slice(samples, from, to, kind), kind, unit).NormalizedValue;
    }
}
