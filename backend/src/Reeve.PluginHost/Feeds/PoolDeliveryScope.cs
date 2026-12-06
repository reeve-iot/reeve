using Reeve.PluginHost.Instances;

namespace Reeve.PluginHost.Feeds;

internal sealed class PoolDeliveryScope
{
    private readonly object gate = new();
    private readonly CancellationTokenSource source = new();
    private Task? cancelling;
    private bool released;

    public PoolDeliveryScope() => Token = source.Token;

    public CancellationToken Token { get; }

    public void RequestCancel(Action<Exception> failed)
    {
        lock (gate)
        {
            if (released || cancelling is not null)
            {
                return;
            }

            cancelling = PluginCalls.Observed(Task.Run(source.CancelAsync, CancellationToken.None), failed);
        }
    }

    public void Release()
    {
        Task? pending;
        lock (gate)
        {
            if (released)
            {
                return;
            }

            released = true;
            pending = cancelling;
        }

        if (pending is null)
        {
            source.Dispose();
            return;
        }

        _ = pending.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            source,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
