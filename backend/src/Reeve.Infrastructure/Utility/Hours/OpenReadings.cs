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

        var series = new OpenSeries(books, use);
        var bounds = series.Bounds;
        var earliest = bounds.Values.Min();
        var rows = db.TelemetrySamples.AsNoTracking()
            .Where(sample => sample.RecordedAtUtc >= earliest && sample.NumericValue != null)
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

        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(ct))
        {
            series.Add((row.LogicalDeviceId, row.MetricName), new SourceReading(row.RecordedAtUtc, row.Value));
        }

        series.Complete();
    }
}
