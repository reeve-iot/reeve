using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Feeds;

namespace Reeve.PluginHost.Feeds;

internal sealed class PoolFeedSubscriptions<TSnapshot>(
    Guid instanceId,
    string feed,
    Func<TSnapshot, PluginFeedItemKey> keyOf,
    TimeProvider clock,
    ILogger logger) : IDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<Func<TSnapshot, CancellationToken, Task>, PluginFeedSubscriberQueue<TSnapshot>> queues = [];
    private bool disposed;

    public bool Any
    {
        get
        {
            lock (gate)
            {
                return queues.Count > 0;
            }
        }
    }

    public void Subscribe(Func<TSnapshot, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, typeof(PoolStateFeeds));
            if (!queues.ContainsKey(handler))
            {
                queues[handler] = new PluginFeedSubscriberQueue<TSnapshot>(instanceId, feed, (snapshot, stop) => Budgeted(handler, snapshot, stop), keyOf, logger, clock);
            }
        }
    }

    public void Unsubscribe(Func<TSnapshot, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        PluginFeedSubscriberQueue<TSnapshot>? queue;
        lock (gate)
        {
            if (!queues.Remove(handler, out queue))
            {
                return;
            }
        }

        queue.Dispose();
    }

    public void Enqueue(TSnapshot snapshot)
    {
        PluginFeedSubscriberQueue<TSnapshot>[] targets;
        lock (gate)
        {
            targets = [.. queues.Values];
        }

        foreach (var queue in targets)
        {
            queue.Enqueue(snapshot);
        }
    }

    public void Dispose()
    {
        PluginFeedSubscriberQueue<TSnapshot>[] ended;
        lock (gate)
        {
            disposed = true;
            ended = [.. queues.Values];
            queues.Clear();
        }

        foreach (var queue in ended)
        {
            queue.Dispose();
        }
    }

    private async Task Budgeted(Func<TSnapshot, CancellationToken, Task> handler, TSnapshot snapshot, CancellationToken stop)
    {
        using var budget = new CancellationTokenSource(PoolFeedLimits.DeliveryDeadline, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, budget.Token);
        var running = Task.Run(() => handler(snapshot, linked.Token) ?? Task.CompletedTask, CancellationToken.None);
        try
        {
            await running.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (DeadlinePassed(budget, stop))
        {
            _ = running.ContinueWith(
                (finished, state) => PoolFeedLog.FailedAfterDeadline(logger, finished.Exception!.GetBaseException(), feed, instanceId),
                null,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        if (DeadlinePassed(budget, stop))
        {
            PoolFeedLog.DeadlineExceeded(logger, feed, instanceId, PoolFeedLimits.DeliveryDeadline, keyOf(snapshot).LogicalDeviceId);
        }
    }

    private static bool DeadlinePassed(CancellationTokenSource budget, CancellationToken stop) => budget.IsCancellationRequested && !stop.IsCancellationRequested;
}
