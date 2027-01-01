using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;

namespace Reeve.Infrastructure.Utility.Hours;

internal sealed record RawExtent(DateTimeOffset? FirstAtUtc, IReadOnlyList<DateTimeOffset> NewestFirst)
{
    public DateTimeOffset? FirstHourUtc => FirstAtUtc is { } first ? UtcHour.StartOf(first) : null;

    public DateTimeOffset LastAggregateBucket(DateTimeOffset now) => (FirstHourUtc ?? ClosingTime.CloseTo(now)) - UtcHour.Length;
}

internal sealed record History(
    DateTimeOffset ClosedUntilUtc, SourceReading? Last, DateTimeOffset? FirstHourUtc, IReadOnlyList<HourUse> Hours);

internal sealed class HistoryBuilder
{
    private readonly HourFolder folder = new();
    private readonly DateTimeOffset closedUntilUtc;
    private readonly DateTimeOffset heldUntilUtc;
    private readonly DateTimeOffset? firstHourUtc;
    private readonly SegmentBuilder? raw;
    private readonly SourceReading? carried;

    public HistoryBuilder(
        MeterSource meter,
        Held held,
        DateTimeOffset now,
        RawExtent extent,
        IReadOnlyList<DeviceTelemetryHourlyRow> aggregated)
    {
        var lastReadingAt = extent.NewestFirst.Count > 0 ? extent.NewestFirst[0] : LastAggregatedAt(aggregated);
        heldUntilUtc = held.Until(now, lastReadingAt);
        closedUntilUtc = lastReadingAt is null ? ClosingTime.CloseTo(now) : ClosingTime.EndFor(meter.Kind, now, heldUntilUtc);
        var aggregateLimit = extent.FirstHourUtc is { } firstRawHour && firstRawHour < closedUntilUtc
            ? firstRawHour
            : closedUntilUtc;
        var older = aggregated.Where(hour => hour.Bucket < aggregateLimit).ToList();
        firstHourUtc = older.Count > 0 ? older[0].Bucket : extent.FirstHourUtc;

        RawFromUtc = extent.FirstHourUtc;
        if (older.Count > 0 && meter.Kind == MeasurementKind.InstantaneousPower)
        {
            carried = EstimatePower(meter, older, extent);
            RawFromUtc = extent.FirstAtUtc;
        }
        else if (older.Count > 0)
        {
            carried = EstimatePoints(meter, older, aggregateLimit);
        }

        if (RawFromUtc is { } from)
        {
            raw = SegmentBuilder.For(
                meter.Kind, meter.Unit, new SegmentWindow(from, closedUntilUtc, MeterHourMarks.None, folder.Add), carried);
        }
    }

    public DateTimeOffset? RawFromUtc { get; }

    public void Add(SourceReading reading) => raw?.Add(reading);

    public History Complete()
    {
        raw?.Complete(heldUntilUtc);
        return new History(closedUntilUtc, raw is null ? carried : raw.Last, firstHourUtc, folder.ToHours());
    }

    private static DateTimeOffset? LastAggregatedAt(IReadOnlyList<DeviceTelemetryHourlyRow> hours) =>
        hours.Count > 0 ? LastTickOf(hours[^1].Bucket) : null;

    private static DateTimeOffset LastTickOf(DateTimeOffset bucket) => bucket + UtcHour.Length - TimeSpan.FromTicks(1);

    private SourceReading? EstimatePower(MeterSource meter, List<DeviceTelemetryHourlyRow> hours, RawExtent extent)
    {
        var until = extent.FirstAtUtc ?? heldUntilUtc;
        return PowerHourEstimate.Fill(
            hours,
            MeterScale.Of(meter.Kind, meter.Unit),
            PowerHourEstimate.TypicalGap(extent.NewestFirst),
            until < closedUntilUtc ? until : closedUntilUtc,
            folder.Add);
    }

    private SourceReading? EstimatePoints(MeterSource meter, List<DeviceTelemetryHourlyRow> hours, DateTimeOffset end)
    {
        var segments = SegmentBuilder.For(
            meter.Kind, meter.Unit, new SegmentWindow(hours[0].Bucket, end, MeterHourMarks.Estimated, folder.Add), carried: null);
        foreach (var hour in hours)
        {
            var value = meter.Kind == MeasurementKind.CumulativeCounter ? hour.Max : hour.Sum;
            if (value is { } read) segments.Add(new SourceReading(LastTickOf(hour.Bucket), read));
        }

        segments.Complete(heldUntilUtc);
        return segments.Last;
    }
}
