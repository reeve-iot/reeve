using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Feeds;

internal sealed class PoolFeedTable<TSnapshot>(Guid instanceId, FeedKind kind, HostCalls calls, ILogger logger)
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, Entry> entries = [];
    private bool disposed;

    public void Subscribe(Func<TSnapshot, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Entry entry;
        bool existing;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, typeof(PoolStateFeeds));
            var found = entries.Values.FirstOrDefault(candidate => candidate.Handler.Equals(handler));
            existing = found is not null;
            entry = found ?? new Entry(Guid.NewGuid(), handler);
            if (!existing)
            {
                entries.Add(entry.Id, entry);
            }
        }

        if (existing)
        {
            if (entry.Outcome.Task.GetAwaiter().GetResult() is { } earlier)
            {
                throw earlier;
            }

            return;
        }

        try
        {
            calls.Blocking(
                FeedTargets.Subscribe,
                new FeedSubscribeRequest(instanceId, entry.Id, kind),
                PoolFeedJson.Default.FeedSubscribeRequest,
                PoolProtocolJson.Default.PoolEmpty);
        }
        catch (Exception exception)
        {
            var mapped = ToPluginException(exception);
            Detach(entry);
            entry.Outcome.TrySetResult(mapped);
            if (!IsRefusal(exception))
            {
                _ = SendUnsubscribeAsync(entry.Id);
            }

            if (ReferenceEquals(mapped, exception))
            {
                throw;
            }

            throw mapped;
        }

        entry.Outcome.TrySetResult(null);
    }

    public void Unsubscribe(Func<TSnapshot, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Entry? entry;
        lock (gate)
        {
            entry = entries.Values.FirstOrDefault(candidate => candidate.Handler.Equals(handler));
            if (entry is null)
            {
                return;
            }

            entries.Remove(entry.Id);
        }

        CancelRunning(entry);
        _ = SendUnsubscribeAfterOutcomeAsync(entry);
    }

    public async Task<bool> DeliverAsync(Guid subscriptionId, TSnapshot snapshot, CancellationToken cancellationToken)
    {
        Entry entry;
        var scope = new PoolDeliveryScope();
        lock (gate)
        {
            if (!entries.TryGetValue(subscriptionId, out entry!))
            {
                scope.Release();
                return false;
            }

            entry.Running.Add(scope);
        }

        try
        {
            using var registration = cancellationToken.Register(() => scope.RequestCancel(CancelFailed));
            try
            {
                if (entry.Handler(snapshot, scope.Token) is { } running)
                {
                    await running.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (scope.Token.IsCancellationRequested)
            {
                PoolFeedLog.HandlerCancelled(logger, kind, instanceId, subscriptionId);
            }
            catch (Exception exception)
            {
                PoolFeedLog.HandlerFailed(logger, exception, kind, instanceId, subscriptionId);
            }
        }
        finally
        {
            lock (gate)
            {
                entry.Running.Remove(scope);
            }

            scope.Release();
        }

        return true;
    }

    public void Dispose()
    {
        List<PoolDeliveryScope> running;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            running = entries.Values.SelectMany(entry => entry.Running).ToList();
            entries.Clear();
        }

        foreach (var scope in running)
        {
            scope.RequestCancel(CancelFailed);
        }
    }

    private static Exception ToPluginException(Exception exception) =>
        exception switch
        {
            HostCallFailedException { Code: FeedCodes.SubscriptionLimit } => new InvalidOperationException("The instance has too many state feed subscriptions.", exception),
            HostCallFailedException { Code: HandleCodes.Limit } => new InvalidOperationException("The instance has too many things open in the host.", exception),
            _ => exception,
        };

    private void Detach(Entry entry)
    {
        lock (gate)
        {
            if (!entries.Remove(entry.Id))
            {
                return;
            }
        }

        CancelRunning(entry);
    }

    private void CancelRunning(Entry entry)
    {
        List<PoolDeliveryScope> running;
        lock (gate)
        {
            running = entry.Running.ToList();
        }

        foreach (var scope in running)
        {
            scope.RequestCancel(CancelFailed);
        }
    }

    private void CancelFailed(Exception exception) => PoolFeedLog.CancelFailed(logger, exception, kind, instanceId);

    private static bool IsRefusal(Exception exception) =>
        exception is ArgumentException or HostCallFailedException
        {
            Code: FeedCodes.SubscriptionLimit or HandleCodes.Limit or HostFaultCodes.FacadeNotGranted or PluginCallCodes.InstanceUnknown,
        };

    private async Task SendUnsubscribeAfterOutcomeAsync(Entry entry)
    {
        if (await entry.Outcome.Task.ConfigureAwait(false) is not null)
        {
            return;
        }

        await SendUnsubscribeAsync(entry.Id).ConfigureAwait(false);
    }

    private async Task SendUnsubscribeAsync(Guid subscriptionId)
    {
        try
        {
            await calls.CallAsync(
                FeedTargets.Unsubscribe,
                new FeedUnsubscribeRequest(instanceId, subscriptionId),
                PoolFeedJson.Default.FeedUnsubscribeRequest,
                PoolProtocolJson.Default.PoolEmpty,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            PoolFeedLog.UnsubscribeFailed(logger, exception, kind, subscriptionId, instanceId);
        }
    }

    private sealed class Entry(Guid id, Func<TSnapshot, CancellationToken, Task> handler)
    {
        public Guid Id { get; } = id;

        public Func<TSnapshot, CancellationToken, Task> Handler { get; } = handler;

        public TaskCompletionSource<Exception?> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<PoolDeliveryScope> Running { get; } = [];
    }
}
