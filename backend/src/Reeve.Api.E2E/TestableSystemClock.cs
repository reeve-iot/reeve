using Reeve.Application.Abstractions;

namespace Reeve.Api.E2E;

public sealed class TestableSystemClock(TimeProvider time) : ISystemClock
{
    private DateTimeOffset? _frozenAt;
    private readonly Lock _lock = new();

    public DateTimeOffset UtcNow
    {
        get { lock (_lock) return _frozenAt ?? time.GetUtcNow(); }
    }

    public void AdvanceTime(TimeSpan duration)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(duration.Ticks);
        lock (_lock) { _frozenAt = (_frozenAt ?? time.GetUtcNow()).Add(duration); }
    }

    public void SetNow(DateTimeOffset now)
    {
        lock (_lock) { _frozenAt = now; }
    }

    public void Reset()
    {
        lock (_lock) { _frozenAt = null; }
    }
}
