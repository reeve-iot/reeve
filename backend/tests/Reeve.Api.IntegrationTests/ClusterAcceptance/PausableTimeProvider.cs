namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class PausableTimeProvider : TimeProvider
{
    private readonly object sync = new();
    private List<Action>? held;

    public bool IsPaused
    {
        get
        {
            lock (sync)
            {
                return held is not null;
            }
        }
    }

    public void Pause()
    {
        lock (sync)
        {
            held ??= [];
        }
    }

    public void Resume()
    {
        List<Action> due;
        lock (sync)
        {
            due = held ?? [];
            held = null;
        }

        foreach (var callback in due)
        {
            callback();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        base.CreateTimer(_ => Fire(() => callback(state)), null, dueTime, period);

    private void Fire(Action callback)
    {
        lock (sync)
        {
            if (held is not null)
            {
                held.Add(callback);
                return;
            }
        }

        callback();
    }
}
