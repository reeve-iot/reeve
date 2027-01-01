using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility.Hours;

internal static class Profiles
{
    public static MeterUse Read(
        MeasurementKind kind,
        string unit,
        DateTimeOffset from,
        DateTimeOffset to,
        DateTimeOffset heldUntil,
        IEnumerable<(DateTimeOffset At, double Value)> readings)
    {
        var segments = new List<UseSegment>();
        SegmentBuilder.For(kind, unit, new SegmentWindow(from, to, MeterHourMarks.None, segments.Add), carried: null)
            .Replay(readings.Select(reading => new SourceReading(reading.At, reading.Value)), heldUntil);
        return MeterUse.Of(kind, unit, segments);
    }

    public static MeterUse Read(
        UtilityMeter meter, DateTimeOffset from, DateTimeOffset to, params (DateTimeOffset At, double Value)[] readings) =>
        Read(meter.MeasurementKind, meter.Unit, from, to, to, readings);

    public static MeterUse Points(
        UtilityMeter meter, MeterHourMarks marks, params (DateTimeOffset At, double Use)[] points) =>
        MeterUse.Of(
            meter.MeasurementKind,
            meter.Unit,
            [.. points.Select(point => new UseSegment(point.At, point.At, point.Use, marks))]);

    public static MeterUse Points(UtilityMeter meter, params (DateTimeOffset At, double Use)[] points) =>
        Points(meter, MeterHourMarks.None, points);
}
