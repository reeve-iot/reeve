using Reeve.Application.Abstractions;

namespace Reeve.Api.E2E;

public sealed class TestableSystemClock : ISystemClock
{
    private DateTimeOffset _utcNow = DateTimeOffset.UtcNow;
    private readonly Lock _lock = new();

    public DateTimeOffset UtcNow
    {
        get { lock (_lock) return _utcNow; }
    }

    public void AdvanceTime(TimeSpan duration)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(duration.Ticks);
        lock (_lock) { _utcNow = _utcNow.Add(duration); }
    }

    public void SetNow(DateTimeOffset now)
    {
        lock (_lock) { _utcNow = now; }
    }

    public void Reset()
    {
        lock (_lock) { _utcNow = DateTimeOffset.UtcNow; }
    }
}
