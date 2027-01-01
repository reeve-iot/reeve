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
    private MeterHour()
    {
    }

    public Guid MeterId { get; private set; }
    public DateTimeOffset HourUtc { get; private set; }
    public double Use { get; private set; }
    public MeterHourMarks Marks { get; private set; }
}

public sealed class MeterLedger
{
    private MeterLedger()
    {
    }

    public Guid MeterId { get; private set; }
    public Guid SourceDeviceId { get; private set; }
    public string SourceProperty { get; private set; } = null!;
    public string Unit { get; private set; } = null!;
    public MeasurementKind MeasurementKind { get; private set; }
    public DateTimeOffset ClosedUntilUtc { get; private set; }
    public DateTimeOffset? LastReadingAtUtc { get; private set; }
    public double? LastValue { get; private set; }
}
