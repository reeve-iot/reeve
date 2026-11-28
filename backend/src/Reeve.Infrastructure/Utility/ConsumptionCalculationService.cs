using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal static class ConsumptionCalculator
{
    private static readonly TimeSpan SparseGapThreshold = TimeSpan.FromHours(2);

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

        if (sorted.Count > 2)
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

            if (medianGap > 2 * modeGap && modeGap > 0)
            {
                if (!result.Flags.Contains(UsageQualityFlag.SparseSamples))
                {
                    var updatedFlags = result.Flags.ToList();
                    updatedFlags.Remove(UsageQualityFlag.Ok);
                    updatedFlags.Add(UsageQualityFlag.SparseSamples);
                    return result with { Flags = updatedFlags };
                }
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

        if (sorted.Count == 1)
        {
            flags.Add(UsageQualityFlag.SparseSamples);
            flags.Add(UsageQualityFlag.PartialEstimate);
            return new UsageResult(0, 0, normalizedUnit, flags);
        }

        if (!(MeterUnits.TryGet(unit, out var power) && power.Quantity == MeterQuantity.Power))
        {
            flags.Add(UsageQualityFlag.UnsupportedConversion);
            return new UsageResult(0, 0, normalizedUnit, flags);
        }

        double rawWh = 0;
        var hasSparseGap = false;

        for (var i = 0; i < sorted.Count - 1; i++)
        {
            var deltaHours = (sorted[i + 1].RecordedAtUtc - sorted[i].RecordedAtUtc).TotalHours;
            var avgPower = (sorted[i].NumericValue + sorted[i + 1].NumericValue) / 2.0;
            rawWh += avgPower * deltaHours;

            if (sorted[i + 1].RecordedAtUtc - sorted[i].RecordedAtUtc > SparseGapThreshold)
                hasSparseGap = true;
        }

        if (hasSparseGap)
        {
            flags.Add(UsageQualityFlag.SparseSamples);
            flags.Add(UsageQualityFlag.PartialEstimate);
        }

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

internal sealed class ConsumptionCalculationService(ReeveDbContext db, ILogger<ConsumptionCalculationService>? logger = null) : IConsumptionCalculationService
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
        var samples = await WindowSamplesAsync(meter, fromUtc, toUtc, ct);
        return meter.MeasurementKind == MeasurementKind.InstantaneousPower
            ? SampleSlicingHelper.Slice(await AnchorPowerAsync(meter, samples, fromUtc, toUtc, ct), fromUtc, toUtc, meter.MeasurementKind)
            : samples;
    }

    private async Task<List<SamplePoint>> WindowSamplesAsync(
        UtilityMeter meter,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        var hours = await AggregatedHoursAsync(meter, fromUtc, toUtc, ct);
        if (hours.Count == 0)
            return await RawSamplesAsync(meter, fromUtc, toUtc, ct);

        var head = await RawSamplesAsync(meter, fromUtc, hours[0].Bucket, ct);
        var tail = new List<SamplePoint>();
        await AppendRawWindowAsync(tail, meter, hours[^1].Bucket + HourlySamplePoints.Hour, toUtc, ct);
        return HourlySamplePoints.Stitch(head, meter.MeasurementKind, hours, tail);
    }

    private async Task<List<SamplePoint>> AnchorPowerAsync(
        UtilityMeter meter,
        List<SamplePoint> samples,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        IReadOnlyCollection<(Guid LogicalDeviceId, string MetricName)> series = [(meter.SourceDeviceId, meter.SourceProperty)];
        var anchored = new List<SamplePoint>(samples.Count + 2);
        if (samples.Count == 0 || samples[0].RecordedAtUtc > fromUtc)
        {
            anchored.AddRange((await counterFeed.EdgePointsAsync(series, fromUtc, CounterReadingFeed.Edge.LastBefore, ct))
                .Select(reading => new SamplePoint(reading.Bucket, reading.Value)));
        }

        anchored.AddRange(samples);
        if (samples.Count == 0 || samples[^1].RecordedAtUtc < toUtc)
        {
            anchored.AddRange((await counterFeed.EdgePointsAsync(series, toUtc, CounterReadingFeed.Edge.FirstAtOrAfter, ct))
                .Select(reading => new SamplePoint(reading.Bucket, reading.Value)));
        }

        return anchored;
    }

    private async Task<IReadOnlyList<DeviceTelemetryHourlyRow>> AggregatedHoursAsync(
        UtilityMeter meter,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        if (!HourlyReadPlan.MayUseHours(meter.MeasurementKind, fromUtc, toUtc)) return [];

        IReadOnlyCollection<(Guid LogicalDeviceId, string MetricName)> series = [(meter.SourceDeviceId, meter.SourceProperty)];
        var probed = (await counterFeed.EdgePointsAsync(series, HourlyReadPlan.HourStart(fromUtc), CounterReadingFeed.Edge.FirstAtOrAfter, ct))
            .Select(reading => (DateTimeOffset?)reading.Bucket)
            .FirstOrDefault();
        var firstRaw = HourlyReadPlan.FirstRaw(fromUtc, toUtc, probed);
        var rawReadings = (await hourlyQueries.GetHourlyTotalsAsync(series, firstRaw - HourlySamplePoints.Hour, toUtc, ct)).Sum(t => t.Count);
        if (HourlyReadPlan.Buckets(meter.MeasurementKind, fromUtc, toUtc, probed, rawReadings) is not { } buckets) return [];

        return await hourlyQueries.GetHourlyAggregatesAsync(series, buckets.First, buckets.Last, ct);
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
