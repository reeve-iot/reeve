using Microsoft.Extensions.Time.Testing;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class GraceClock : TimeProvider
{
    private readonly FakeTimeProvider grace = new();
    private readonly object gate = new();
    private readonly TimeSpan sessionGrace;
    private readonly bool strict;
    private TaskCompletionSource? expected;
    private string? fault;
    private bool checking = true;

    public GraceClock(TimeSpan sessionGrace, bool strict = false)
    {
        this.sessionGrace = sessionGrace;
        this.strict = strict;
    }

    public Task ExpectGraceTimer()
    {
        lock (gate)
        {
            expected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return expected.Task;
        }
    }

    public void PassGrace() => grace.Advance(sessionGrace);

    public void ThrowIfFaulted()
    {
        lock (gate)
        {
            if (fault is not null)
            {
                throw new InvalidOperationException(fault);
            }
        }
    }

    public void StopChecking()
    {
        lock (gate)
        {
            checking = false;
        }
    }

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow();

    public override long GetTimestamp() => System.GetTimestamp();

    public override long TimestampFrequency => System.TimestampFrequency;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        TaskCompletionSource? signal = null;
        lock (gate)
        {
            if (dueTime == sessionGrace)
            {
                if (expected is not null)
                {
                    signal = expected;
                    expected = null;
                }
                else if (strict && checking)
                {
                    fault ??= $"A timer with the due time of the session grace ({sessionGrace.TotalSeconds:0} s) was created while no session end was awaited. The container tells the grace timer by its due time and cannot tell this one from it; give the container a heartbeat whose grace (3 x heartbeat + 15 s) equals the due time of no other timer.";
                }
            }
        }

        if (signal is null)
        {
            return System.CreateTimer(callback, state, dueTime, period);
        }

        var timer = grace.CreateTimer(callback, state, dueTime, period);
        signal.TrySetResult();
        return timer;
    }
}
