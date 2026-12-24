using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost;

internal sealed class TeardownClock
{
    private readonly TaskCompletionSource ended;
    private readonly ITimer? timer;
    private volatile string? current;

    public TeardownClock(TimeSpan budget, TimeProvider timeProvider)
    {
        Budget = budget;
        ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        timer = timeProvider.CreateTimer(static state => ((TeardownClock)state!).End(), this, budget, Timeout.InfiniteTimeSpan);
    }

    private TeardownClock(TeardownClock parent)
    {
        Budget = parent.Budget;
        ended = parent.ended;
    }

    public TimeSpan Budget { get; }

    public bool Ended => ended.Task.IsCompleted;

    public string? Step => current;

    public TeardownClock Fork() => new(this);

    public void Enter(string name) => current = name;

    public async Task<bool> WaitAsync(Task step)
    {
        if (step.IsCompleted)
        {
            return true;
        }

        if (Ended)
        {
            return false;
        }

        await Task.WhenAny(step, ended.Task).ConfigureAwait(false);
        return step.IsCompleted;
    }

    private void End()
    {
        ended.TrySetResult();
        timer?.Dispose();
    }

    public PoolCallException Overran(string subject) =>
        new(PoolCallCodes.DeadlineExceeded, $"The teardown of {subject} did not end within {Budget.TotalSeconds:0} s at {current ?? "its start"}; it continues in the pool.");
}
