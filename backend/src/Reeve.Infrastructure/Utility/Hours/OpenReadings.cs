using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility.Hours;

internal static class OpenReadings
{
    public static async Task ForEachAsync(
        ReeveDbContext db,
        IReadOnlyCollection<MeterBook.Current> books,
        Action<MeterBook.Current, IReadOnlyList<SourceReading>> use,
        CancellationToken ct)
    {
        if (books.Count == 0) return;

        var open = books.ToLookup(book => (LogicalDeviceId: book.Source.DeviceId, MetricName: book.Source.Property));
        var bounds = open.ToDictionary(series => series.Key, series => series.Min(ReadFrom));
        var earliest = bounds.Values.Min();
        var rows = db.TelemetrySamples.AsNoTracking()
            .Where(sample => sample.RecordedAtUtc >= EF.Constant(earliest) && sample.NumericValue != null)
            .Where(SeriesPredicate.AnyOf<TelemetrySample>(bounds.Keys, pair =>
            {
                var from = bounds[pair];
                return sample => sample.LogicalDeviceId == pair.LogicalDeviceId && sample.MetricName == pair.MetricName
                    && sample.RecordedAtUtc >= from;
            }))
            .OrderBy(sample => sample.LogicalDeviceId).ThenBy(sample => sample.MetricName)
            .ThenBy(sample => sample.RecordedAtUtc).ThenBy(sample => sample.Id)
            .Select(sample => new
            {
                sample.LogicalDeviceId,
                sample.MetricName,
                sample.RecordedAtUtc,
                Value = sample.NumericValue!.Value,
            });

        var unread = bounds.Keys.ToHashSet();
        var readings = new List<SourceReading>();
        (Guid LogicalDeviceId, string MetricName)? current = null;
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(ct))
        {
            var series = (row.LogicalDeviceId, row.MetricName);
            if (current is { } finished && finished != series)
            {
                Finish(finished);
            }

            current = series;
            readings.Add(new SourceReading(row.RecordedAtUtc, row.Value));
        }

        if (current is { } last) Finish(last);
        foreach (var silent in unread.ToList()) Finish(silent);

        void Finish((Guid LogicalDeviceId, string MetricName) series)
        {
            foreach (var book in open[series]) use(book, readings);
            unread.Remove(series);
            readings.Clear();
        }
    }

    private static DateTimeOffset ReadFrom(MeterBook.Current book)
    {
        var late = book.ClosedUntilUtc - ClosingTime.ReportingGrace;
        return book.Last is { } last && last.AtUtc > late ? last.AtUtc : late;
    }
}
