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
            return new UsageResult(0, 0, normalizedUnit, flags) { Measured = false };
        }

        if (sorted.Count == 1)
        {
            flags.Add(UsageQualityFlag.SparseSamples);
            return new UsageResult(0, 0, normalizedUnit, flags) { Measured = false };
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
            return new UsageResult(0, 0, normalizedUnit, flags) { Measured = false };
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
            return new UsageResult(0, 0, normalizedUnit, flags) { Measured = false };
        }

        if (!(MeterUnits.TryGet(unit, out var power) && power.Quantity == MeterQuantity.Power))
        {
            flags.Add(UsageQualityFlag.UnsupportedConversion);
            return new UsageResult(0, 0, normalizedUnit, flags) { Measured = false };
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
        return new UsageResult(rawWh, normalizedKwh, normalizedUnit, flags) { Measured = sorted.Count > 1 };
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

    private static readonly TimeSpan LongestRawBatch = TimeSpan.FromDays(7);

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

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>>> GetCounterSamplesAsync(
        IReadOnlyCollection<UtilityMeter> counters,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        var series = counters.Select(meter => (meter.SourceDeviceId, meter.SourceProperty)).ToArray();
        List<CounterReading> readings = [];
        if (toUtc - fromUtc > LongestRawBatch)
        {
            readings = await counterFeed.ReadThroughHoursAsync(series, fromUtc, toUtc, ct);
        }
        else
        {
            await foreach (var reading in counterFeed.ReadAsync(series, fromUtc, toUtc, ct))
                readings.Add(reading);
        }

        var bySeries = readings.ToLookup(
            reading => (reading.LogicalDeviceId, reading.MetricName),
            reading => new SamplePoint(reading.Bucket, reading.Value));
        return counters.ToDictionary(
            meter => meter.Id,
            IReadOnlyList<SamplePoint> (meter) => [.. bySeries[(meter.SourceDeviceId, meter.SourceProperty)]]);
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
        var averaged = meter.MeasurementKind == MeasurementKind.InstantaneousPower
            ? hours.TakeWhile(hour => firstRaw >= toUtc || hour.Bucket < HourlyReadPlan.HourStart(firstRaw)).ToList()
            : hours;
        var tail = new List<SamplePoint>();
        if (averaged.Count == hours.Count)
        {
            await AppendRawWindowAsync(tail, meter, hours[^1].Bucket + HourlySamplePoints.Hour, toUtc, ct);
        }
        else
        {
            var measuredFrom = averaged.Count == 0 ? hours[0].Bucket : averaged[^1].Bucket + HourlySamplePoints.Hour;
            tail.AddRange(await MeasuredPowerHoursAsync(meter, measuredFrom, hours[^1].Bucket, ct));
            await AppendRawWindowAsync(tail, meter, hours[^1].Bucket, toUtc, ct);
        }

        return HourlySamplePoints.Stitch(head, meter.MeasurementKind, averaged, tail);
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
        var states = await db.DeviceSources.AsNoTracking()
            .Where(source => source.LogicalDeviceId == meter.SourceDeviceId && source.CurrentState != null)
            .Select(source => new
            {
                source.Health,
                source.CurrentState!.CapturedAtUtc,
                source.CurrentState.TypedStateJson,
                source.CurrentState.CapabilityDescriptorJson,
            })
            .ToListAsync(ct);
        var holding = states
            .Where(state => HeldCapabilityKeys.Of(state.TypedStateJson, state.CapabilityDescriptorJson)?.Contains(meter.SourceProperty) ?? true)
            .ToList();
        if (holding.Any(state => state.Health != SourceHealth.Offline)) return now;

        var lastReading = await EdgeSampleAsync(meter, now, CounterReadingFeed.Edge.LastAtOrBefore, ct);
        return holding.Select(state => state.CapturedAtUtc)
            .Concat(lastReading.Select(reading => reading.RecordedAtUtc))
            .DefaultIfEmpty(now)
            .Max();
    }

    private async Task<IEnumerable<SamplePoint>> EdgeSampleAsync(
        UtilityMeter meter,
        DateTimeOffset boundaryUtc,
        CounterReadingFeed.Edge edge,
        CancellationToken ct) =>
        (await counterFeed.EdgePointsAsync([(meter.SourceDeviceId, meter.SourceProperty)], boundaryUtc, edge, ct))
            .Select(reading => new SamplePoint(reading.Bucket, reading.Value));

    private async Task<IEnumerable<SamplePoint>> MeasuredPowerHoursAsync(
        UtilityMeter meter,
        DateTimeOffset fromHour,
        DateTimeOffset toHour,
        CancellationToken ct)
    {
        var hours = await db.Database.SqlQuery<MeasuredPowerHour>($"""
            SELECT hour_end AS "EndUtc",
                   min(at) AS "FirstReadingUtc",
                   sum(watts * extract(epoch FROM least(next_at, hour_end) - at)::float8)
                       / extract(epoch FROM hour_end - min(at))::float8 AS "AverageWatts",
                   max(watts) FILTER (WHERE next_at >= hour_end) AS "LastWatts"
            FROM (SELECT time_bucket('1 hour', "RecordedAtUtc") + interval '1 hour' AS hour_end,
                         "RecordedAtUtc" AS at,
                         "NumericValue" AS watts,
                         lead("RecordedAtUtc", 1, 'infinity') OVER (ORDER BY "RecordedAtUtc", "Id") AS next_at
                  FROM telemetry.device_telemetry
                  WHERE logical_device_id = {meter.SourceDeviceId} AND "MetricName" = {meter.SourceProperty} AND "NumericValue" IS NOT NULL
                    AND "RecordedAtUtc" >= {fromHour} AND "RecordedAtUtc" < {toHour}) readings
            GROUP BY hour_end
            """).OrderBy(hour => hour.EndUtc).ToListAsync(ct);
        return hours.SelectMany(hour => new[]
        {
            new SamplePoint(hour.FirstReadingUtc, hour.AverageWatts),
            new SamplePoint(hour.EndUtc, hour.LastWatts),
        });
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

    private sealed record MeasuredPowerHour(DateTimeOffset EndUtc, DateTimeOffset FirstReadingUtc, double AverageWatts, double LastWatts);

    private sealed record SampleRow(DateTimeOffset RecordedAtUtc, Guid Id, double NumericValue);
}
