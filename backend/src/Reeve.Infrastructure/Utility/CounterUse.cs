using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Utility.Hours;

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

    internal static Func<DateTimeOffset, DateTimeOffset> OnGrid(TimeSpan span) => at =>
    {
        var floor = at.UtcTicks - at.UtcTicks % span.Ticks;
        return new DateTimeOffset(floor == at.UtcTicks ? floor - span.Ticks : floor, TimeSpan.Zero);
    };

    internal sealed partial class Accumulator(Func<DateTimeOffset, DateTimeOffset> bucketOf, ILogger? log = null)
    {
        private readonly SortedDictionary<DateTimeOffset, (double Use, bool Reset)> byBucket = [];
        private SourceReading? previous;
        private bool negativeLogged;

        public bool Measured { get; private set; }

        public void Add(SourceReading reading)
        {
            if (reading.Value < 0)
            {
                if (!negativeLogged && log is not null) LogNegativeReadingSkipped(log, reading.AtUtc);
                negativeLogged = true;
                return;
            }

            if (previous is { } before)
            {
                var (use, reset) = Step(before.Value, reading.Value);
                var start = bucketOf(reading.AtUtc);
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
