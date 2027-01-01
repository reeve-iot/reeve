namespace Reeve.Domain.Entities;

[Flags]
public enum MeterHourMarks : short
{
    None = 0,
    CounterReset = 1,
    Estimated = 2
}

public sealed class MeterHour
{
    public required Guid MeterId { get; init; }
    public required DateTimeOffset HourUtc { get; init; }
    public required double Use { get; init; }
    public required MeterHourMarks Marks { get; init; }
}

public sealed class MeterLedger
{
    public required Guid MeterId { get; init; }
    public required Guid SourceDeviceId { get; init; }
    public required string SourceProperty { get; init; }
    public required string Unit { get; init; }
    public required MeasurementKind MeasurementKind { get; init; }
    public required DateTimeOffset ClosedUntilUtc { get; init; }
    public DateTimeOffset? LastReadingAtUtc { get; init; }
    public double? LastValue { get; init; }
}
