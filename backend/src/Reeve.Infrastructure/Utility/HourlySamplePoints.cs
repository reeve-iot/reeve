using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;

namespace Reeve.Infrastructure.Utility;

internal static class HourlySamplePoints
{
    internal static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static readonly TimeSpan LastTickOfHour = Hour - TimeSpan.FromTicks(1);

    public static IEnumerable<SamplePoint> Of(
        MeasurementKind kind,
        IEnumerable<DeviceTelemetryHourlyRow> rows,
        IReadOnlyDictionary<DateTimeOffset, double>? heldAfterHour = null) => kind switch
    {
        MeasurementKind.CumulativeCounter => rows
            .Where(row => row.Max.HasValue)
            .Select(row => new SamplePoint(row.Bucket + Hour, row.Max!.Value)),
        MeasurementKind.DeltaUsage => rows
            .Where(row => row.Sum.HasValue)
            .Select(row => new SamplePoint(row.Bucket + LastTickOfHour, row.Sum!.Value)),
        _ => rows
            .Where(row => row.Avg.HasValue)
            .SelectMany(row => new[]
            {
                new SamplePoint(row.Bucket, row.Avg!.Value),
                heldAfterHour is not null && heldAfterHour.TryGetValue(row.Bucket, out var held)
                    ? new SamplePoint(row.Bucket + Hour, held)
                    : new SamplePoint(row.Bucket + LastTickOfHour, row.Avg.Value, LineToNext: true)
            })
    };

    public static List<SamplePoint> Stitch(
        IEnumerable<SamplePoint> rawHead,
        MeasurementKind kind,
        IEnumerable<DeviceTelemetryHourlyRow> hours,
        IEnumerable<SamplePoint> rawTail,
        IReadOnlyDictionary<DateTimeOffset, double>? heldAfterHour = null)
    {
        var samples = rawHead.ToList();
        samples.AddRange(Of(kind, hours, heldAfterHour));
        samples.AddRange(rawTail);
        return samples;
    }

    public static DateTimeOffset FirstHourAtOrAfter(DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        var floor = new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
        return floor == utc ? floor : floor + Hour;
    }
}
