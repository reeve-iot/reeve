using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Envelope;

internal sealed class LaneSequencer
{
    private readonly Dictionary<string, Task> tails = [];

    public async Task<T> RunAsync<T>(string? lane, TimeSpan? deadline, TimeProvider clock, CancellationToken cancellationToken, Func<TimeSpan?, (Task<T> Result, Task Settled)> work)
    {
        if (lane is null)
        {
            return await work(deadline).Result.ConfigureAwait(false);
        }

        var entered = clock.GetTimestamp();
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (tails)
        {
            previous = tails.GetValueOrDefault(lane, Task.CompletedTask);
            tails[lane] = mine.Task;
        }

        Task? settled = null;
        try
        {
            await WaitForAsync(previous, deadline, clock, cancellationToken).ConfigureAwait(false);
            var run = work(Remaining(deadline, entered, clock));
            settled = run.Settled;
            return await run.Result.ConfigureAwait(false);
        }
        finally
        {
            Release(lane, mine, settled ?? previous);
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

    private void Release(string lane, TaskCompletionSource mine, Task after)
    {
        if (after.IsCompleted)
        {
            Complete(lane, mine);
        }
        else
        {
            _ = after.ContinueWith(_ => Complete(lane, mine), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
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
