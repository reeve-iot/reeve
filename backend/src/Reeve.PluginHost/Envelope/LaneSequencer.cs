using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Envelope;

internal sealed class LaneSequencer
{
    private readonly Dictionary<string, Task> tails = [];

    public async Task<T> RunAsync<T>(string? lane, TimeSpan? deadline, TimeProvider clock, CancellationToken cancellationToken, Func<TimeSpan?, Task<T>> work)
    {
        if (lane is null)
        {
            return await work(deadline).ConfigureAwait(false);
        }

        var entered = clock.GetTimestamp();
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (tails)
        {
            previous = tails.GetValueOrDefault(lane, Task.CompletedTask);
            tails[lane] = mine.Task;
        }

        try
        {
            await WaitForAsync(previous, deadline, clock, cancellationToken).ConfigureAwait(false);
            return await work(Remaining(deadline, entered, clock)).ConfigureAwait(false);
        }
        finally
        {
            Release(lane, mine, previous);
        }
    }

    private static TimeSpan? Remaining(TimeSpan? deadline, long entered, TimeProvider clock)
    {
        var remaining = deadline - clock.GetElapsedTime(entered);
        return remaining is { } left && left <= TimeSpan.Zero ? throw DeadlineExceeded() : remaining;
    }

    private static async Task WaitForAsync(Task previous, TimeSpan? deadline, TimeProvider clock, CancellationToken cancellationToken)
    {
        try
        {
            await previous.WaitAsync(deadline ?? Timeout.InfiniteTimeSpan, clock, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw DeadlineExceeded();
        }
    }

    private static PoolCallException DeadlineExceeded() => new(PoolCallCodes.DeadlineExceeded, "The call exceeded its deadline.");

    private void Release(string lane, TaskCompletionSource mine, Task previous)
    {
        if (previous.IsCompleted)
        {
            Complete(lane, mine);
        }
        else
        {
            _ = previous.ContinueWith(_ => Complete(lane, mine), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private void Complete(string lane, TaskCompletionSource mine)
    {
        lock (tails)
        {
            if (tails.TryGetValue(lane, out var tail) && tail == mine.Task)
            {
                tails.Remove(lane);
            }
        }

        mine.TrySetResult();
    }
}
