using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility.Hours;

internal readonly record struct SourceReading(DateTimeOffset AtUtc, double Value);

internal readonly record struct UseSegment(DateTimeOffset FromUtc, DateTimeOffset ToUtc, double Use, MeterHourMarks Marks)
{
    public bool IsPoint => FromUtc == ToUtc;
}

internal readonly record struct HourUse(DateTimeOffset HourUtc, double Use, MeterHourMarks Marks);
