using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public readonly record struct StreamId(long Milliseconds, long Sequence) : IComparable<StreamId>
{
    public static readonly StreamId Zero = new(0, 0);

    public int CompareTo(StreamId other)
    {
        var byMs = Milliseconds.CompareTo(other.Milliseconds);
        return byMs != 0 ? byMs : Sequence.CompareTo(other.Sequence);
    }

    public static bool operator <(StreamId left, StreamId right) => left.CompareTo(right) < 0;
    public static bool operator >(StreamId left, StreamId right) => left.CompareTo(right) > 0;
    public static bool operator <=(StreamId left, StreamId right) => left.CompareTo(right) <= 0;
    public static bool operator >=(StreamId left, StreamId right) => left.CompareTo(right) >= 0;

    public StreamId NextMs(long nowMs) => new(Math.Max(nowMs, Milliseconds + 1), 0);

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Milliseconds}-{Sequence}");

    public static StreamId Parse(string text) =>
        TryParse(text, out var id) ? id : throw new FormatException($"Not a stream id: '{text}'.");

    public static bool TryParse([NotNullWhen(true)] string? text, out StreamId id)
    {
        id = Zero;
        if (text is null) return false;
        var dash = text.IndexOf('-');
        if (dash <= 0) return false;
        if (!long.TryParse(text.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var ms)) return false;
        if (!long.TryParse(text.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var seq)) return false;
        id = new StreamId(ms, seq);
        return true;
    }
}
