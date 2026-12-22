namespace Reeve.Infrastructure.Plugins;

public sealed class PluginStartupState
{
    private readonly TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int settleWaiters;

    public bool IsSettled => settled.Task.IsCompleted;

    public void MarkSettled() => settled.TrySetResult();

    public async Task WaitSettledAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref settleWaiters);
        try
        {
            await settled.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref settleWaiters);
        }
    }

    internal int SettleWaiters => Volatile.Read(ref settleWaiters);
}
