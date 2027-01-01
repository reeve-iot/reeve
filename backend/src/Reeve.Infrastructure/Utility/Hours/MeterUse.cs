using Reeve.Application.Utility;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility.Hours;

internal sealed class MeterUse
{
    private readonly MeterScale scale;
    private readonly IReadOnlyList<UseSegment> segments;
    private readonly bool pending;

    private MeterUse(MeterScale scale, IReadOnlyList<UseSegment> segments, bool pending)
    {
        this.scale = scale;
        this.segments = segments;
        this.pending = pending;
    }

    public static MeterUse Of(MeasurementKind kind, string unit, IReadOnlyList<UseSegment> orderedSegments) =>
        new(MeterScale.Of(kind, unit), orderedSegments, pending: false);

    public static MeterUse FromHours(MeasurementKind kind, string unit, IEnumerable<HourUse> orderedHours) =>
        Of(kind, unit, [.. orderedHours.Select(hour => new UseSegment(hour.HourUtc, hour.HourUtc + UtcHour.Length, hour.Use, hour.Marks))]);

    public static MeterUse Pending(MeasurementKind kind, string unit) => new(MeterScale.Of(kind, unit), [], pending: true);

    public UsageResult In(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        if (pending) return Result(0, [UsageQualityFlag.HistoryPending], measured: false);
        if (!scale.Measures) return Result(0, [UsageQualityFlag.UnsupportedConversion], measured: false);

        double use = 0;
        var marks = MeterHourMarks.None;
        var measured = false;
        for (var i = FirstEndingAtOrAfter(fromUtc); i < segments.Count && segments[i].FromUtc < toUtc; i++)
        {
            var segment = segments[i];
            if (Share(segment, fromUtc, toUtc) is not { } share) continue;

            use += segment.Use * share;
            marks |= segment.Marks;
            measured = true;
        }

        var flags = new List<UsageQualityFlag>();
        if (!measured) flags.Add(UsageQualityFlag.MissingSamples);
        if (marks.HasFlag(MeterHourMarks.CounterReset)) flags.Add(UsageQualityFlag.CounterResetDetected);
        if (marks.HasFlag(MeterHourMarks.Estimated)) flags.Add(UsageQualityFlag.PartialEstimate);
        if (measured && !scale.Supported) flags.Add(UsageQualityFlag.UnsupportedConversion);
        if (flags.Count == 0) flags.Add(UsageQualityFlag.Ok);

        return Result(use, flags, measured);
    }

    private static double? Share(UseSegment segment, DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        if (segment.IsPoint) return segment.FromUtc >= fromUtc ? 1 : null;

        var from = segment.FromUtc > fromUtc ? segment.FromUtc : fromUtc;
        var to = segment.ToUtc < toUtc ? segment.ToUtc : toUtc;
        return to > from ? (to - from) / (segment.ToUtc - segment.FromUtc) : null;
    }

    private int FirstEndingAtOrAfter(DateTimeOffset at)
    {
        int low = 0, high = segments.Count;
        while (low < high)
        {
            var middle = (low + high) >> 1;
            if (segments[middle].ToUtc < at) low = middle + 1;
            else high = middle;
        }

        return low;
    }

    private UsageResult Result(double use, IReadOnlyList<UsageQualityFlag> flags, bool measured) =>
        new(use, scale.NormalizedUnit, flags) { Measured = measured };
}
