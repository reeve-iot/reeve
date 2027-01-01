using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;

namespace Reeve.Infrastructure.Utility.Hours;

internal static class PowerHourEstimate
{
    public static TimeSpan? TypicalGap(IReadOnlyList<DateTimeOffset> readingTimes)
    {
        if (readingTimes.Count < 2) return null;

        var ordered = readingTimes.Order().ToList();
        var gaps = ordered.Skip(1).Select((at, index) => at - ordered[index]).Order().ToList();
        var middle = gaps.Count / 2;
        return gaps.Count % 2 == 1 ? gaps[middle] : (gaps[middle - 1] + gaps[middle]) / 2;
    }

    public static SourceReading? Fill(
        IReadOnlyList<DeviceTelemetryHourlyRow> hours,
        MeterScale scale,
        TimeSpan? typicalGap,
        DateTimeOffset until,
        Action<UseSegment> emit)
    {
        var usable = hours.Where(hour => hour is { Avg: not null, Min: not null }).ToList();
        for (var i = 0; i < usable.Count; i++)
        {
            var (start, average, minimum) = (usable[i].Bucket, usable[i].Avg!.Value, usable[i].Min!.Value);
            var end = start + UtcHour.Length;
            var share = typicalGap is { } gap ? Math.Min(1, usable[i].Count * (gap / UtcHour.Length)) : 1;
            Emit(start, end, average * share + minimum * (1 - share));
            Emit(end, i + 1 < usable.Count ? usable[i + 1].Bucket : until, minimum);
        }

        return usable.Count == 0
            ? null
            : new SourceReading(usable[^1].Bucket + UtcHour.Length - TimeSpan.FromTicks(1), usable[^1].Min!.Value);

        void Emit(DateTimeOffset from, DateTimeOffset to, double watts)
        {
            if (to > from) emit(new UseSegment(from, to, scale.Energy(watts, to - from), MeterHourMarks.Estimated));
        }
    }
}
