using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal static class ConsumptionCalculator
{
    private static readonly TimeSpan SparseLineThreshold = TimeSpan.FromHours(2);

    public static UsageResult Calculate(
        IReadOnlyList<SamplePoint> samples,
        MeasurementKind measurementKind,
        string unit,
        ILogger? log = null)
    {
        var sorted = samples.OrderBy(s => s.RecordedAtUtc).ToList();

        var result = measurementKind switch
        {
            MeasurementKind.CumulativeCounter => CalculateCumulative(sorted, unit, log),
            MeasurementKind.DeltaUsage => CalculateDelta(sorted, unit),
            MeasurementKind.InstantaneousPower => CalculateInstantaneous(sorted, unit),
            _ => throw new ArgumentOutOfRangeException(nameof(measurementKind), measurementKind, null)
        };

        if (sorted.Count > 2 && measurementKind != MeasurementKind.InstantaneousPower)
        {
            var gaps = new List<double>();
            for (int i = 0; i < sorted.Count - 1; i++)
            {
                gaps.Add((sorted[i + 1].RecordedAtUtc - sorted[i].RecordedAtUtc).TotalMinutes);
            }

            var modeGap = gaps.GroupBy(g => Math.Round(g))
                             .OrderByDescending(g => g.Count())
                             .First().Key;

            var sortedGaps = gaps.OrderBy(g => g).ToList();
            var medianGap = sortedGaps[sortedGaps.Count / 2];

            if (medianGap > 2 * modeGap && modeGap > 0 && !result.Flags.Contains(UsageQualityFlag.SparseSamples))
            {
                var updatedFlags = result.Flags.ToList();
                updatedFlags.Remove(UsageQualityFlag.Ok);
                updatedFlags.Add(UsageQualityFlag.SparseSamples);
                return result with { Flags = updatedFlags };
            }
        }

        return result;
    }

    private static UsageResult CalculateCumulative(List<SamplePoint> sorted, string unit, ILogger? log)
    {
        var flags = new List<UsageQualityFlag>();
        var (_, normalizedUnit, _) = NormalizeUnit(unit, 0);

        if (sorted.Count == 0)
        {
            flags.Add(UsageQualityFlag.MissingSamples);
            return new UsageResult(0, 0, normalizedUnit, flags);
        }

        if (sorted.Count == 1)
        {
            flags.Add(UsageQualityFlag.SparseSamples);
            return new UsageResult(0, 0, normalizedUnit, flags);
        }

        var (rawUsage, counterReset) = CounterUse.Total(sorted, log);

        if (counterReset)
            flags.Add(UsageQualityFlag.CounterResetDetected);

        var (normalizedValue, normalizedUnit2, supported) = NormalizeUnit(unit, rawUsage);
        if (!supported)
            flags.Add(UsageQualityFlag.UnsupportedConversion);

        if (flags.Count == 0)
            flags.Add(UsageQualityFlag.Ok);

        return new UsageResult(rawUsage, normalizedValue, normalizedUnit2, flags);
    }

    private static UsageResult CalculateDelta(List<SamplePoint> sorted, string unit)
    {
        var flags = new List<UsageQualityFlag>();
        var (_, normalizedUnit, _) = NormalizeUnit(unit, 0);

        if (sorted.Count == 0)
        {
            flags.Add(UsageQualityFlag.MissingSamples);
            return new UsageResult(0, 0, normalizedUnit, flags);
        }

        var rawUsage = sorted.Sum(s => s.NumericValue);

        var (normalizedValue, normalizedUnit2, supported) = NormalizeUnit(unit, rawUsage);
        if (!supported)
            flags.Add(UsageQualityFlag.UnsupportedConversion);

        if (flags.Count == 0)
            flags.Add(UsageQualityFlag.Ok);

        return new UsageResult(rawUsage, normalizedValue, normalizedUnit2, flags);
    }

    private static UsageResult CalculateInstantaneous(List<SamplePoint> sorted, string unit)
    {
        var flags = new List<UsageQualityFlag>();
        const string normalizedUnit = "kWh";

        if (sorted.Count == 0)
        {
            flags.Add(UsageQualityFlag.MissingSamples);
            return new UsageResult(0, 0, normalizedUnit, flags);
        }

        if (!(MeterUnits.TryGet(unit, out var power) && power.Quantity == MeterQuantity.Power))
        {
            flags.Add(UsageQualityFlag.UnsupportedConversion);
            return new UsageResult(0, 0, normalizedUnit, flags);
        }

        double rawWh = 0;
        var hasSparseLine = false;

        for (var i = 0; i < sorted.Count - 1; i++)
        {
            var (current, next) = (sorted[i], sorted[i + 1]);
            var span = next.RecordedAtUtc - current.RecordedAtUtc;
            var watts = current.LineToNext ? (current.NumericValue + next.NumericValue) / 2.0 : current.NumericValue;
            rawWh += watts * span.TotalHours;
            hasSparseLine |= current.LineToNext && span > SparseLineThreshold;
        }

        if (hasSparseLine)
            flags.Add(UsageQualityFlag.SparseSamples);
        if (hasSparseLine || sorted.Count == 1)
            flags.Add(UsageQualityFlag.PartialEstimate);
        if (flags.Count == 0)
            flags.Add(UsageQualityFlag.Ok);

        var normalizedKwh = rawWh / 1000.0;
        return new UsageResult(rawWh, normalizedKwh, normalizedUnit, flags);
    }

    internal static (double NormalizedValue, string NormalizedUnit, bool Supported) NormalizeUnit(
        string unit,
        double rawValue)
    {
        return MeterUnits.TryGet(unit, out var known) && known.Quantity != MeterQuantity.Power
            ? (rawValue / known.PerNormalizedUnit, known.Normalized, true)
            : (rawValue, unit, false);
    }
}

internal sealed class ConsumptionCalculationService(
    ReeveDbContext db,
    TimeProvider timeProvider,
    ILogger<ConsumptionCalculationService>? logger = null) : IConsumptionCalculationService
{
    private const int MaxSamplesInMemory = 10000;

    private readonly CounterReadingFeed counterFeed = new(db);

    private readonly DeviceTelemetryHourlyQueries hourlyQueries = new(db);

    public async Task<UsageResult> CalculateAsync(
        UtilityMeter meter,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        var samples = await GetSamplesAsync(meter, fromUtc, toUtc, ct);
        return Calculate(samples, meter.MeasurementKind, meter.Unit);
    }

    public async Task<IReadOnlyList<SamplePoint>> GetSamplesAsync(
        UtilityMeter meter,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        return meter.MeasurementKind == MeasurementKind.InstantaneousPower
            ? await PowerSamplesAsync(meter, fromUtc, toUtc, ct)
            : await WindowSamplesAsync(meter, fromUtc, toUtc, ct);
    }

    private async Task<List<SamplePoint>> WindowSamplesAsync(
        UtilityMeter meter,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        var (hours, firstRaw) = await AggregatedHoursAsync(meter, fromUtc, toUtc, ct);
        if (hours.Count == 0)
            return await RawSamplesAsync(meter, fromUtc, toUtc, ct);

        var head = await RawSamplesAsync(meter, fromUtc, hours[0].Bucket, ct);
        var tail = new List<SamplePoint>();
        await AppendRawWindowAsync(tail, meter, hours[^1].Bucket + HourlySamplePoints.Hour, toUtc, ct);
        var heldAfterHour = await LastReadingsBeforeEmptyHoursAsync(meter, hours, firstRaw, ct);
        return HourlySamplePoints.Stitch(head, meter.MeasurementKind, hours, tail, heldAfterHour);
    }

    private async Task<IReadOnlyList<SamplePoint>> PowerSamplesAsync(
        UtilityMeter meter,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        var until = toUtc < now ? toUtc : now;
        if (until <= fromUtc) return [];

        var samples = await WindowSamplesAsync(meter, fromUtc, until, ct);
        if (samples.Count == 0 || samples[0].RecordedAtUtc > fromUtc)
            samples.InsertRange(0, await EdgeSampleAsync(meter, fromUtc, CounterReadingFeed.Edge.LastBefore, ct));
        if (samples.Count == 0) return samples;

        if (samples[^1].LineToNext)
            samples.AddRange(await EdgeSampleAsync(meter, until, CounterReadingFeed.Edge.FirstAtOrAfter, ct));

        var held = SampleSlicingHelper.HoldUntil(samples, await HeldUntilAsync(meter, now, ct));
        return SampleSlicingHelper.Slice(held, fromUtc, until, meter.MeasurementKind);
    }

    private async Task<DateTimeOffset> HeldUntilAsync(UtilityMeter meter, DateTimeOffset now, CancellationToken ct)
    {
        var sources = await db.DeviceSources.AsNoTracking()
            .Where(source => source.LogicalDeviceId == meter.SourceDeviceId)
            .Select(source => new { source.Health, LastReportUtc = (DateTimeOffset?)source.CurrentState!.LastSeenAtUtc })
            .ToListAsync(ct);
        if (sources.Any(source => source.Health != SourceHealth.Offline)) return now;

        var lastReading = await EdgeSampleAsync(meter, now, CounterReadingFeed.Edge.LastAtOrBefore, ct);
        return sources.Select(source => source.LastReportUtc)
            .Concat(lastReading.Select(reading => (DateTimeOffset?)reading.RecordedAtUtc))
            .Max() ?? now;
    }

    private async Task<IEnumerable<SamplePoint>> EdgeSampleAsync(
        UtilityMeter meter,
        DateTimeOffset boundaryUtc,
        CounterReadingFeed.Edge edge,
        CancellationToken ct) =>
        (await counterFeed.EdgePointsAsync([(meter.SourceDeviceId, meter.SourceProperty)], boundaryUtc, edge, ct))
            .Select(reading => new SamplePoint(reading.Bucket, reading.Value));

    private async Task<Dictionary<DateTimeOffset, double>> LastReadingsBeforeEmptyHoursAsync(
        UtilityMeter meter,
        IReadOnlyList<DeviceTelemetryHourlyRow> hours,
        DateTimeOffset firstRaw,
        CancellationToken ct)
    {
        if (meter.MeasurementKind != MeasurementKind.InstantaneousPower) return [];

        var beforeEmpty = hours
            .Where((hour, i) => i == hours.Count - 1 || hours[i + 1].Bucket > hour.Bucket + HourlySamplePoints.Hour)
            .Select(hour => hour.Bucket)
            .Where(bucket => bucket >= HourlyReadPlan.HourStart(firstRaw))
            .ToArray();
        if (beforeEmpty.Length == 0) return [];

        var (deviceId, metric) = (meter.SourceDeviceId, meter.SourceProperty);
        var readings = await db.Set<DeviceTelemetryHourlyRow>()
            .Where(hour => hour.LogicalDeviceId == deviceId && hour.MetricName == metric && beforeEmpty.Contains(hour.Bucket))
            .Select(hour => new
            {
                hour.Bucket,
                Last = db.TelemetrySamples
                    .Where(s => s.LogicalDeviceId == deviceId && s.MetricName == metric && s.NumericValue != null
                        && s.RecordedAtUtc >= hour.Bucket && s.RecordedAtUtc < hour.Bucket.AddHours(1))
                    .OrderByDescending(s => s.RecordedAtUtc).ThenByDescending(s => s.Id)
                    .Select(s => s.NumericValue)
                    .FirstOrDefault(),
            })
            .Where(hour => hour.Last != null)
            .ToListAsync(ct);
        return readings.ToDictionary(hour => hour.Bucket, hour => hour.Last!.Value);
    }

    private async Task<(IReadOnlyList<DeviceTelemetryHourlyRow> Hours, DateTimeOffset FirstRaw)> AggregatedHoursAsync(
        UtilityMeter meter,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        if (!HourlyReadPlan.MayUseHours(meter.MeasurementKind, fromUtc, toUtc)) return ([], fromUtc);

        IReadOnlyCollection<(Guid LogicalDeviceId, string MetricName)> series = [(meter.SourceDeviceId, meter.SourceProperty)];
        var probed = (await counterFeed.EdgePointsAsync(series, HourlyReadPlan.HourStart(fromUtc), CounterReadingFeed.Edge.FirstAtOrAfter, ct))
            .Select(reading => (DateTimeOffset?)reading.Bucket)
            .FirstOrDefault();
        var firstRaw = HourlyReadPlan.FirstRaw(fromUtc, toUtc, probed);
        var rawReadings = (await hourlyQueries.GetHourlyTotalsAsync(series, firstRaw - HourlySamplePoints.Hour, toUtc, ct)).Sum(t => t.Count);
        if (HourlyReadPlan.Buckets(meter.MeasurementKind, fromUtc, toUtc, probed, rawReadings) is not { } buckets) return ([], firstRaw);

        return (await hourlyQueries.GetHourlyAggregatesAsync(series, buckets.First, buckets.Last, ct), firstRaw);
    }

    private async Task<List<SamplePoint>> RawSamplesAsync(
        UtilityMeter meter,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        var samples = new List<SamplePoint>();
        if (meter.MeasurementKind == MeasurementKind.CumulativeCounter)
        {
            await foreach (var reading in counterFeed.ReadAsync([(meter.SourceDeviceId, meter.SourceProperty)], fromUtc, toUtc, ct))
                samples.Add(new SamplePoint(reading.Bucket, reading.Value));
            return samples;
        }

        await AppendRawWindowAsync(samples, meter, fromUtc, toUtc, ct);
        return samples;
    }

    private async Task AppendRawWindowAsync(
        List<SamplePoint> samples,
        UtilityMeter meter,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        var deviceId = meter.SourceDeviceId;
        var metric = meter.SourceProperty;
        var series = db.TelemetrySamples.AsNoTracking()
            .Where(s => s.LogicalDeviceId == deviceId && s.MetricName == metric && s.NumericValue != null);
        series = meter.MeasurementKind == MeasurementKind.CumulativeCounter
            ? series.Where(s => s.RecordedAtUtc > fromUtc && s.RecordedAtUtc <= toUtc)
            : series.Where(s => s.RecordedAtUtc >= fromUtc && s.RecordedAtUtc < toUtc);

        SampleRow? cursor = null;
        while (true)
        {
            var window = series;
            if (cursor is not null)
            {
                var (after, afterId) = (cursor.RecordedAtUtc, cursor.Id);
                window = window.Where(s => EF.Functions.GreaterThan(ValueTuple.Create(s.RecordedAtUtc, s.Id), ValueTuple.Create(after, afterId)));
            }

            var batch = await window
                .OrderBy(s => s.RecordedAtUtc).ThenBy(s => s.Id)
                .Select(s => new SampleRow(s.RecordedAtUtc, s.Id, s.NumericValue!.Value))
                .Take(MaxSamplesInMemory)
                .ToListAsync(ct);

            if (batch.Count == 0) break;

            samples.AddRange(batch.Select(row => new SamplePoint(row.RecordedAtUtc, row.NumericValue)));
            if (batch.Count < MaxSamplesInMemory) break;

            cursor = batch[^1];
        }
    }

    public UsageResult Calculate(IReadOnlyList<SamplePoint> samples, MeasurementKind measurementKind, string unit)
    {
        return ConsumptionCalculator.Calculate(samples, measurementKind, unit, logger);
    }

    private sealed record SampleRow(DateTimeOffset RecordedAtUtc, Guid Id, double NumericValue);
}
