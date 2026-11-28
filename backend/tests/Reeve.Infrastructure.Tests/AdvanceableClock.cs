namespace Reeve.Infrastructure.Tests;

internal sealed class AdvanceableClock(DateTimeOffset start) : TimeProvider
{
    private TimeSpan elapsed;
    private TimeSpan wallStep;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => elapsed.Ticks;

    public override DateTimeOffset GetUtcNow() => start + elapsed + wallStep;

    public void Advance(TimeSpan by) => elapsed += by;

    public void StepWallClock(TimeSpan by) => wallStep += by;
}
