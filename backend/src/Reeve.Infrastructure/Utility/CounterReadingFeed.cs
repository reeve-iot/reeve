using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Utility;

internal sealed class CounterReading
{
    public Guid LogicalDeviceId { get; set; }
    public string MetricName { get; set; } = null!;
    public DateTimeOffset Bucket { get; set; }
    public double Value { get; set; }
    public string? Unit { get; set; }
}

internal sealed class CounterReadingFeed(ReeveDbContext db)
{
    private readonly DeviceTelemetryHourlyQueries hourlyQueries = new(db);

    public async IAsyncEnumerable<CounterReading> ReadAsync(
        IEnumerable<(Guid LogicalDeviceId, string MetricName)> series,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var counters = series.Distinct().ToArray();
        if (counters.Length == 0) yield break;

        var carried = new HashSet<(Guid, string)>();
        foreach (var carry in await EdgePointsAsync(counters, fromUtc, Edge.LastAtOrBefore, ct))
        {
            carried.Add((carry.LogicalDeviceId, carry.MetricName));
            yield return carry;
        }

        var withoutRaw = counters.Where(s => !carried.Contains(s)).ToArray();
        if (withoutRaw.Length > 0)
        {
            foreach (var reading in await HourlyBeforeRawAsync(withoutRaw, fromUtc, toUtc, ct))
                yield return reading;
        }

        var rows = db.TelemetrySamples.AsNoTracking()
            .Where(s => s.RecordedAtUtc > fromUtc && s.RecordedAtUtc <= toUtc && s.NumericValue != null)
            .Where(SeriesPredicate.AnyOf<TelemetrySample>(counters, pair =>
                s => s.LogicalDeviceId == pair.LogicalDeviceId && s.MetricName == pair.MetricName))
            .OrderBy(s => s.LogicalDeviceId).ThenBy(s => s.MetricName).ThenBy(s => s.RecordedAtUtc).ThenBy(s => s.Id)
            .Select(ReadingOf);

        await foreach (var reading in rows.AsAsyncEnumerable().WithCancellation(ct))
            yield return reading;
    }

    public async Task<List<CounterReading>> ReadThroughHoursAsync(
        IEnumerable<(Guid LogicalDeviceId, string MetricName)> series,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        var counters = series.Distinct().ToArray();
        var firstHour = FirstHourAtOrAfter(fromUtc);
        var lastHour = UtcHour.StartOf(toUtc - UtcHour.Length);
        if (counters.Length == 0 || lastHour < firstHour)
        {
            var all = new List<CounterReading>();
            await foreach (var reading in ReadAsync(counters, fromUtc, toUtc, ct))
                all.Add(reading);
            return all;
        }

        var readings = new List<CounterReading>();
        await AddOpeningReadingsAsync(counters, fromUtc, readings, ct);

        readings.AddRange(await RawReadingsAsync(
            s => s.RecordedAtUtc > fromUtc && s.RecordedAtUtc < firstHour,
            SeriesPredicate.AnyOf<TelemetrySample>(counters, pair =>
                s => s.LogicalDeviceId == pair.LogicalDeviceId && s.MetricName == pair.MetricName),
            ct));

        var rawFrom = counters.ToDictionary(s => s, _ => firstHour);
        foreach (var row in await hourlyQueries.GetHourlyAggregatesAsync(counters, firstHour, lastHour, ct))
        {
            rawFrom[(row.LogicalDeviceId, row.MetricName)] = row.Bucket + UtcHour.Length;
            if (row.Max is { } value)
                readings.Add(HourEnd(row, value));
        }

        var tailFrom = rawFrom.Values.Min();
        readings.AddRange(await RawReadingsAsync(
            s => s.RecordedAtUtc >= tailFrom && s.RecordedAtUtc <= toUtc,
            SeriesPredicate.AnyOf<TelemetrySample>(counters, pair =>
            {
                var start = rawFrom[pair];
                return s => s.LogicalDeviceId == pair.LogicalDeviceId && s.MetricName == pair.MetricName && s.RecordedAtUtc >= start;
            }),
            ct));

        return [.. readings.OrderBy(r => r.LogicalDeviceId).ThenBy(r => r.MetricName).ThenBy(r => r.Bucket)];
    }

    private static DateTimeOffset FirstHourAtOrAfter(DateTimeOffset at)
    {
        var start = UtcHour.StartOf(at);
        return start == at ? start : start + UtcHour.Length;
    }

    private async Task AddOpeningReadingsAsync(
        (Guid LogicalDeviceId, string MetricName)[] counters,
        DateTimeOffset fromUtc,
        List<CounterReading> readings,
        CancellationToken ct)
    {
        var carried = new HashSet<(Guid, string)>();
        foreach (var carry in await EdgePointsAsync(counters, fromUtc, Edge.LastAtOrBefore, ct))
        {
            carried.Add((carry.LogicalDeviceId, carry.MetricName));
            readings.Add(carry);
        }

        var uncarried = counters.Where(s => !carried.Contains(s)).ToArray();
        if (uncarried.Length > 0)
        {
            foreach (var before in await hourlyQueries.GetLastAtOrBeforeAsync(uncarried, fromUtc - UtcHour.Length, ct))
            {
                if (before.Max is { } value)
                    readings.Add(HourEnd(before, value));
            }
        }
    }

    private Task<List<CounterReading>> RawReadingsAsync(
        Expression<Func<TelemetrySample, bool>> window,
        Expression<Func<TelemetrySample, bool>> series,
        CancellationToken ct) =>
        db.TelemetrySamples.AsNoTracking()
            .Where(s => s.NumericValue != null)
            .Where(window)
            .Where(series)
            .OrderBy(s => s.LogicalDeviceId).ThenBy(s => s.MetricName).ThenBy(s => s.RecordedAtUtc).ThenBy(s => s.Id)
            .Select(ReadingOf)
            .ToListAsync(ct);

    private static CounterReading HourEnd(DeviceTelemetryHourlyRow row, double value) => new()
    {
        LogicalDeviceId = row.LogicalDeviceId,
        MetricName = row.MetricName,
        Bucket = row.Bucket + UtcHour.Length,
        Value = value,
        Unit = row.Unit
    };

    private static readonly Expression<Func<TelemetrySample, CounterReading>> ReadingOf = s => new CounterReading
    {
        LogicalDeviceId = s.LogicalDeviceId,
        MetricName = s.MetricName,
        Bucket = s.RecordedAtUtc,
        Value = s.NumericValue!.Value,
        Unit = s.Unit
    };

    internal enum Edge { LastBefore, LastAtOrBefore, FirstAtOrAfter }

    public async Task<List<CounterReading>> EdgePointsAsync(
        IReadOnlyCollection<(Guid LogicalDeviceId, string MetricName)> series,
        DateTimeOffset boundaryUtc,
        Edge edge,
        CancellationToken ct)
    {
        if (series.Count == 0) return [];

        var probes = series.Select(s => EdgeProbe(s.LogicalDeviceId, s.MetricName, boundaryUtc, edge));
        return await probes.Aggregate((all, next) => all.Concat(next)).ToListAsync(ct);
    }

    private IQueryable<CounterReading> EdgeProbe(Guid deviceId, string metric, DateTimeOffset boundaryUtc, Edge edge)
    {
        var rows = db.TelemetrySamples.AsNoTracking().Where(s => s.LogicalDeviceId == deviceId && s.MetricName == metric && s.NumericValue != null);
        var ordered = edge switch
        {
            Edge.LastBefore => rows.Where(s => s.RecordedAtUtc < boundaryUtc).OrderByDescending(s => s.RecordedAtUtc).ThenByDescending(s => s.Id),
            Edge.LastAtOrBefore => rows.Where(s => s.RecordedAtUtc <= boundaryUtc).OrderByDescending(s => s.RecordedAtUtc).ThenByDescending(s => s.Id),
            _ => rows.Where(s => s.RecordedAtUtc >= boundaryUtc).OrderBy(s => s.RecordedAtUtc).ThenBy(s => s.Id)
        };
        return ordered.Take(1).Select(ReadingOf);
    }

    private async Task<List<CounterReading>> HourlyBeforeRawAsync(
        IReadOnlyCollection<(Guid LogicalDeviceId, string MetricName)> series,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken ct)
    {
        var firstRaw = (await EdgePointsAsync(series, fromUtc, Edge.FirstAtOrAfter, ct))
            .ToDictionary(p => (p.LogicalDeviceId, p.MetricName), p => p.Bucket);
        var coveredUntil = series.ToDictionary(s => s, s => firstRaw.TryGetValue(s, out var first) && first < toUtc ? first : toUtc);
        var readings = new List<CounterReading>();

        foreach (var before in await hourlyQueries.GetLastAtOrBeforeAsync(series, fromUtc - UtcHour.Length, ct))
        {
            if (before.Max is { } value)
                readings.Add(new CounterReading { LogicalDeviceId = before.LogicalDeviceId, MetricName = before.MetricName, Bucket = before.Bucket + UtcHour.Length, Value = value, Unit = before.Unit });
        }

        var lastHour = series.Max(s => coveredUntil[s]) - UtcHour.Length;
        if (lastHour <= fromUtc - UtcHour.Length) return readings;

        var rows = await hourlyQueries.GetHourlyAggregatesAsync(series, fromUtc - UtcHour.Length, lastHour, ct);
        foreach (var row in rows)
        {
            var end = row.Bucket + UtcHour.Length;
            if (row.Max is { } value && end > fromUtc && end <= coveredUntil[(row.LogicalDeviceId, row.MetricName)])
                readings.Add(new CounterReading { LogicalDeviceId = row.LogicalDeviceId, MetricName = row.MetricName, Bucket = end, Value = value, Unit = row.Unit });
        }

        return readings;
    }
}
