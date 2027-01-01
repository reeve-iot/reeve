using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility.Hours;

internal readonly record struct SourceReading(DateTimeOffset AtUtc, double Value);

internal readonly record struct UseSegment(DateTimeOffset FromUtc, DateTimeOffset ToUtc, double Use, MeterHourMarks Marks)
{
    public bool IsPoint => FromUtc == ToUtc;

    public static UseSegment OfHour(DateTimeOffset hourUtc, double use, MeterHourMarks marks) =>
        new(hourUtc, hourUtc + UtcHour.Length, use, marks);
}

internal readonly record struct HourUse(DateTimeOffset HourUtc, double Use, MeterHourMarks Marks);
