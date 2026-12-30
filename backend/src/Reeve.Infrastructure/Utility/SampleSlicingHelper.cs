using Reeve.Domain.Entities;
using Reeve.Application.Utility;

namespace Reeve.Infrastructure.Utility;

internal static class SampleSlicingHelper
{
    public static IReadOnlyList<SamplePoint> Slice(
        IReadOnlyList<SamplePoint> samples,
        DateTimeOffset from,
        DateTimeOffset to,
        MeasurementKind kind) => kind switch
        {
            MeasurementKind.CumulativeCounter => SliceCounter(samples, from, to),
            MeasurementKind.InstantaneousPower => SlicePower(samples, from, to),
            _ => SliceSamples(samples, from, to)
        };

    public static IReadOnlyList<SamplePoint> SliceSamples(
        IReadOnlyList<SamplePoint> samples,
        DateTimeOffset from,
        DateTimeOffset toExclusive)
    {
        if (samples.Count == 0) return samples;
        var startIdx = FirstAtOrAfter(samples, from, 0);
        var endIdx = FirstAtOrAfter(samples, toExclusive, startIdx);

        if (endIdx <= startIdx) return Array.Empty<SamplePoint>();
        var result = new SamplePoint[endIdx - startIdx];
        for (int i = 0; i < result.Length; i++) result[i] = samples[startIdx + i];
        return result;
    }

    public static IReadOnlyList<SamplePoint> SliceCounter(IReadOnlyList<SamplePoint> samples, DateTimeOffset from, DateTimeOffset to)
    {
        var afterFrom = FirstAfter(samples, from, 0);
        var afterTo = FirstAfter(samples, to, afterFrom);
        var start = afterFrom > 0 ? afterFrom - 1 : 0;

        var result = new SamplePoint[afterTo - start];
        for (int i = 0; i < result.Length; i++) result[i] = samples[start + i];
        return result;
    }

    public static IReadOnlyList<SamplePoint> HoldUntil(IReadOnlyList<SamplePoint> samples, DateTimeOffset until) =>
        samples.Count > 0 && !samples[^1].LineToNext && samples[^1].RecordedAtUtc < until
            ? [.. samples, samples[^1] with { RecordedAtUtc = until }]
            : samples;

    private static List<SamplePoint> SlicePower(IReadOnlyList<SamplePoint> samples, DateTimeOffset from, DateTimeOffset to)
    {
        var first = FirstAtOrAfter(samples, from, 0);
        var end = FirstAtOrAfter(samples, to, first);
        var result = new List<SamplePoint>(end - first + 2);

        if (first > 0 && first < samples.Count && samples[first].RecordedAtUtc > from)
            result.Add(ValueAt(from, samples[first - 1], samples[first]));
        for (var i = first; i < end; i++) result.Add(samples[i]);
        if (end > 0 && end < samples.Count && from < to)
            result.Add(ValueAt(to, samples[end - 1], samples[end]));

        return result;
    }

    private static SamplePoint ValueAt(DateTimeOffset at, SamplePoint before, SamplePoint after)
    {
        if (!before.LineToNext) return before with { RecordedAtUtc = at };

        var share = (double)(at - before.RecordedAtUtc).Ticks / (after.RecordedAtUtc - before.RecordedAtUtc).Ticks;
        return before with { RecordedAtUtc = at, NumericValue = before.NumericValue + (after.NumericValue - before.NumericValue) * share };
    }

    private static int FirstAtOrAfter(IReadOnlyList<SamplePoint> samples, DateTimeOffset at, int lo)
    {
        int hi = samples.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (samples[mid].RecordedAtUtc < at) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static int FirstAfter(IReadOnlyList<SamplePoint> samples, DateTimeOffset at, int lo)
    {
        int hi = samples.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (samples[mid].RecordedAtUtc <= at) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}
