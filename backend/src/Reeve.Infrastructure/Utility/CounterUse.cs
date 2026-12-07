using Microsoft.Extensions.Logging;
using Reeve.Application.Utility;

namespace Reeve.Infrastructure.Utility;

internal static partial class CounterUse
{
    internal const double ResetBelow = 0.5;

    internal sealed record Bucket(DateTimeOffset Start, double Use, bool Reset);

    internal static (double Use, bool Reset) Step(double previous, double value)
    {
        if (value >= previous) return (value - previous, false);
        return value < previous * ResetBelow ? (value, true) : (0, false);
    }

    internal static List<Bucket> PerBucket(
        SamplePoint? carryIn,
        IEnumerable<SamplePoint> readings,
        Func<DateTimeOffset, DateTimeOffset> bucketOf,
        ILogger? log = null)
    {
        var accumulator = new Accumulator(bucketOf, log);
        if (carryIn is not null) accumulator.Add(carryIn);
        foreach (var reading in readings) accumulator.Add(reading);
        return accumulator.Buckets();
    }

    internal static Func<DateTimeOffset, DateTimeOffset> OnGrid(TimeSpan span) => at =>
    {
        var floor = at.UtcTicks - at.UtcTicks % span.Ticks;
        return new DateTimeOffset(floor == at.UtcTicks ? floor - span.Ticks : floor, TimeSpan.Zero);
    };

    internal static Func<DateTimeOffset, DateTimeOffset> AmongStarts(IReadOnlyList<DateTimeOffset> starts) => at =>
    {
        int lo = 0, hi = starts.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (starts[mid] < at) lo = mid + 1;
            else hi = mid;
        }

        return starts[Math.Max(lo - 1, 0)];
    };

    internal static (double Use, bool Reset) Total(IEnumerable<SamplePoint> readingsFromBaseline, ILogger? log = null)
    {
        var buckets = PerBucket(null, readingsFromBaseline, _ => default, log);
        return (buckets.Sum(b => b.Use), buckets.Any(b => b.Reset));
    }

    internal sealed partial class Accumulator(Func<DateTimeOffset, DateTimeOffset> bucketOf, ILogger? log = null)
    {
        private readonly SortedDictionary<DateTimeOffset, (double Use, bool Reset)> byBucket = [];
        private SamplePoint? previous;
        private bool negativeLogged;

        public bool Measured { get; private set; }

        public void Add(SamplePoint reading)
        {
            if (reading.NumericValue < 0)
            {
                if (!negativeLogged && log is not null) LogNegativeReadingSkipped(log, reading.RecordedAtUtc);
                negativeLogged = true;
                return;
            }

            if (previous is { } before)
            {
                var (use, reset) = Step(before.NumericValue, reading.NumericValue);
                var start = bucketOf(reading.RecordedAtUtc);
                byBucket.TryGetValue(start, out var held);
                byBucket[start] = (held.Use + use, held.Reset || reset);
                Measured = true;
            }

            previous = reading;
        }

        [LoggerMessage(Level = LogLevel.Debug, Message = "Skipped a negative counter reading at {At}")]
        private static partial void LogNegativeReadingSkipped(ILogger logger, DateTimeOffset at);

        public List<Bucket> Buckets() => [.. byBucket.Select(kv => new Bucket(kv.Key, kv.Value.Use, kv.Value.Reset))];
    }
}
