using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility.Hours;

internal interface IMeterUseReader
{
    Task<IReadOnlyDictionary<Guid, MeterUse>> ReadAsync(
        IReadOnlyCollection<UtilityMeter> meters, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct);

    Task<IReadOnlyDictionary<Guid, MeterUse>> ReadCountersAsync(
        IReadOnlyCollection<UtilityMeter> counters, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct);
}

internal sealed class MeterUseReader(
    ReeveDbContext dbContext,
    TimeProvider time,
    IOptions<AutomationFreshnessOptions> freshness,
    ReeveReadDbContext? readDbContext = null) : IMeterUseReader
{
    private static readonly TimeSpan LongestRawRange = TimeSpan.FromDays(7);

    private readonly ReeveDbContext db = readDbContext ?? dbContext;

    public async Task<IReadOnlyDictionary<Guid, MeterUse>> ReadAsync(
        IReadOnlyCollection<UtilityMeter> meters, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct)
    {
        if (meters.Count == 0) return new Dictionary<Guid, MeterUse>();

        var books = await MeterBook.LoadAsync(db, [.. meters.Select(SourceOf).DistinctBy(source => source.MeterId)], ct);
        var current = books.OfType<MeterBook.Current>().ToList();
        var stored = await StoredAsync(current, fromUtc, toUtc, ct);
        var live = await LiveAsync([.. current.Where(book => book.ClosedUntilUtc < toUtc)], ct);

        return books.ToDictionary(book => book.Source.MeterId, book => book switch
        {
            MeterBook.Pending => MeterUse.Pending(book.Source.Kind, book.Source.Unit),
            MeterBook.Current => MeterUse.Of(
                book.Source.Kind,
                book.Source.Unit,
                [.. stored[book.Source.MeterId], .. live.GetValueOrDefault(book.Source.MeterId) ?? []]),
            _ => throw new InvalidOperationException($"Unknown meter book {book.GetType().Name}.")
        });
    }

    public async Task<IReadOnlyDictionary<Guid, MeterUse>> ReadCountersAsync(
        IReadOnlyCollection<UtilityMeter> counters, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct)
    {
        if (counters.Count == 0) return new Dictionary<Guid, MeterUse>();

        var now = time.GetUtcNow();
        var until = toUtc < now ? toUtc : now;
        if (until <= fromUtc)
        {
            return counters.ToDictionary(meter => meter.Id, meter => MeterUse.Of(meter.MeasurementKind, meter.Unit, []));
        }

        var readings = await CounterReadingsAsync(counters, fromUtc, until, ct);
        var held = await HeldAsync([.. counters.Select(SourceOf)], now, ct);

        return counters.ToDictionary(meter => meter.Id, meter =>
        {
            var series = readings[(meter.SourceDeviceId, meter.SourceProperty)].ToList();
            var segments = new List<UseSegment>();
            var builder = SegmentBuilder.For(
                meter.MeasurementKind,
                meter.Unit,
                new SegmentWindow(fromUtc, until, MeterHourMarks.None, segments.Add),
                series.Where(reading => reading.AtUtc <= fromUtc && reading.Value >= 0)
                    .Select(reading => (SourceReading?)reading)
                    .LastOrDefault());
            builder.Replay(
                series.Where(reading => reading.AtUtc > fromUtc),
                held[meter.Id].Until(now, series.Count > 0 ? series[^1].AtUtc : null));
            return MeterUse.Of(meter.MeasurementKind, meter.Unit, segments);
        });
    }

    private static MeterSource SourceOf(UtilityMeter meter) =>
        new(meter.Id, meter.SourceDeviceId, meter.SourceProperty, meter.Unit, meter.MeasurementKind);

    private Task<IReadOnlyDictionary<Guid, Held>> HeldAsync(
        IReadOnlyCollection<MeterSource> sources, DateTimeOffset now, CancellationToken ct) =>
        new HeldUntilReader(db, freshness.Value).ReadAsync(sources, now, ct);

    private async Task<ILookup<Guid, UseSegment>> StoredAsync(
        IReadOnlyCollection<MeterBook.Current> books, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct)
    {
        var closedUntil = books.Where(book => book.ClosedUntilUtc > fromUtc)
            .ToDictionary(book => book.Source.MeterId, book => book.ClosedUntilUtc);
        if (closedUntil.Count == 0) return Array.Empty<UseSegment>().ToLookup(_ => Guid.Empty);

        var ids = closedUntil.Keys.ToList();
        var firstHour = UtcHour.StartOf(fromUtc);
        var newestClosed = closedUntil.Values.Max();
        var end = toUtc < newestClosed ? toUtc : newestClosed;
        var hours = await db.MeterHours.AsNoTracking()
            .Where(hour => ids.Contains(hour.MeterId) && hour.HourUtc >= firstHour && hour.HourUtc < end)
            .OrderBy(hour => hour.MeterId).ThenBy(hour => hour.HourUtc)
            .Select(hour => new { hour.MeterId, hour.HourUtc, hour.Use, hour.Marks })
            .ToListAsync(ct);

        return hours
            .Where(hour => hour.HourUtc < closedUntil[hour.MeterId])
            .ToLookup(hour => hour.MeterId, hour => new UseSegment(hour.HourUtc, hour.HourUtc + UtcHour.Length, hour.Use, hour.Marks));
    }

    private async Task<Dictionary<Guid, List<UseSegment>>> LiveAsync(
        IReadOnlyCollection<MeterBook.Current> books, CancellationToken ct)
    {
        var live = new Dictionary<Guid, List<UseSegment>>();
        if (books.Count == 0) return live;

        var now = time.GetUtcNow();
        var held = await HeldAsync([.. books.Select(book => book.Source)], now, ct);
        await OpenReadings.ForEachAsync(
            db,
            books,
            (book, readings) =>
            {
                var segments = new List<UseSegment>();
                var builder = SegmentBuilder.For(
                    book.Source.Kind,
                    book.Source.Unit,
                    new SegmentWindow(book.ClosedUntilUtc, now, MeterHourMarks.None, segments.Add),
                    book.Last);
                builder.Replay(
                    readings,
                    held[book.Source.MeterId].Until(now, readings.Count > 0 ? readings[^1].AtUtc : book.Last?.AtUtc));
                live[book.Source.MeterId] = segments;
            },
            ct);

        return live;
    }

    private async Task<ILookup<(Guid, string), SourceReading>> CounterReadingsAsync(
        IReadOnlyCollection<UtilityMeter> counters, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct)
    {
        var feed = new CounterReadingFeed(db);
        var series = counters.Select(meter => (meter.SourceDeviceId, meter.SourceProperty)).ToArray();
        List<CounterReading> readings = [];
        if (toUtc - fromUtc > LongestRawRange)
        {
            readings = await feed.ReadThroughHoursAsync(series, fromUtc, toUtc, ct);
        }
        else
        {
            await foreach (var reading in feed.ReadAsync(series, fromUtc, toUtc, ct))
                readings.Add(reading);
        }

        return readings.ToLookup(
            reading => (reading.LogicalDeviceId, reading.MetricName),
            reading => new SourceReading(reading.Bucket, reading.Value));
    }
}
