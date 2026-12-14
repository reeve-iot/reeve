using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal enum AlertQueueResult
{
    Queued,
    Full,
    Retired,
}

internal sealed record QueuedAlert(RepairsIssueRaisedEvent Alert, bool Forwarded);

internal sealed partial class PooledAlertSubscriber(
    PooledPartsOwner owner,
    string subscriberType,
    IPluginHostServices hostServices,
    IPooledScopes scopes,
    Func<IPoolReplicas> replicas,
    IPoolAssignments assignments,
    IPoolHostRefusals refusals,
    PooledAlertForwarding forwarding,
    TimeProvider time,
    ILogger logger) : ISystemAlertSubscriber, IAsyncDisposable
{
    public const int MaxQueued = 64;

    public static readonly TimeSpan DeliveryBound = PoolDeadlines.Call;

    private readonly Channel<QueuedAlert> queue = Channel.CreateBounded<QueuedAlert>(
        new BoundedChannelOptions(MaxQueued) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    private readonly CancellationTokenSource stopping = new();
    private readonly Lock gate = new();
    private readonly List<Task> retiredScopes = [];
    private PooledScope? scope;
    private Task? pump;
    private int disposed;

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        if (TryQueue(alert, forwarded: false) == AlertQueueResult.Full)
        {
            LogQueueFull(logger, owner.PluginTypeId, subscriberType, alert.Code);
        }

        return Task.CompletedTask;
    }

    internal AlertQueueResult TryQueue(RepairsIssueRaisedEvent alert, bool forwarded)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return AlertQueueResult.Retired;
        }

        if (!queue.Writer.TryWrite(new QueuedAlert(alert, forwarded)))
        {
            return Volatile.Read(ref disposed) == 0 ? AlertQueueResult.Full : AlertQueueResult.Retired;
        }

        StartPump();
        return AlertQueueResult.Queued;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        queue.Writer.TryComplete();
        Task? running;
        lock (gate)
        {
            running = pump;
        }

        if (running is not null)
        {
            try
            {
                await running.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                LogPumpFailed(logger, owner.PluginTypeId, subscriberType, exception.GetType().Name);
            }
        }

        var dropped = 0;
        while (queue.Reader.TryRead(out _))
        {
            dropped++;
        }

        if (dropped > 0)
        {
            LogDropped(logger, owner.PluginTypeId, subscriberType, dropped);
        }

        Task[] retired;
        lock (gate)
        {
            retired = [.. retiredScopes];
        }

        await Task.WhenAll(retired).ConfigureAwait(false);
        if (scope is { } current)
        {
            scope = null;
            await current.DisposeAsync().ConfigureAwait(false);
        }

        stopping.Dispose();
    }

    private void StartPump()
    {
        lock (gate)
        {
            if (pump is not null)
            {
                return;
            }

            pump = Task.Run(() => PumpAsync(stopping.Token), CancellationToken.None);
        }
    }

    private async Task PumpAsync(CancellationToken token)
    {
        try
        {
            while (await queue.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (queue.Reader.TryRead(out var queued))
                {
                    token.ThrowIfCancellationRequested();
                    await DeliverAsync(queued, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task DeliverAsync(QueuedAlert queued, CancellationToken token)
    {
        var alert = queued.Alert;
        var step = "open";
        try
        {
            var current = scope is { IsRunning: true } running ? running : null;
            if (current is null)
            {
                current = await OpenAsync(queued, token).ConfigureAwait(false);
                if (current is null)
                {
                    return;
                }

                step = "activate";
                await ActivateAsync(current, token).ConfigureAwait(false);
                scope = current;
            }

            step = "deliver";
            await current.CallAsync(
                AlertTargets.Deliver,
                new AlertDeliveryRequest(alert),
                PoolPluginJson.Default.AlertDeliveryRequest,
                PoolProtocolJson.Default.PoolEmpty,
                DeliveryBound,
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogFailed(logger, owner.PluginTypeId, subscriberType, alert.Code, step, CodeOf(exception), exception.GetType().Name);
        }
    }

    private async Task<PooledScope?> OpenAsync(QueuedAlert queued, CancellationToken token)
    {
        var alert = queued.Alert;
        if (scope is { } ended)
        {
            scope = null;
            Retire(ended);
        }

        if (assignments.PoolOf(owner.PluginTypeId) is not { } poolId)
        {
            LogNotPlaced(logger, owner.PluginTypeId, subscriberType, alert.Code);
            return null;
        }

        if (queued.Forwarded && replicas().TryGetLocal(poolId) is null)
        {
            LogForwardedNotHeld(logger, owner.PluginTypeId, subscriberType, alert.Code, poolId);
            return null;
        }

        if (replicas().TryGetLocal(poolId) is null && await IsHostedElsewhereAsync(alert, poolId, token).ConfigureAwait(false))
        {
            return null;
        }

        if (replicas().TryGetLocal(poolId) is null && !await WaitForReplicaAsync(poolId, token).ConfigureAwait(false))
        {
            LogNoReplica(logger, owner.PluginTypeId, subscriberType, alert.Code, poolId);
            return null;
        }

        return await scopes.OpenAsync(
            owner.ScopeRequest(PluginExtensionGrantScope.DeriveInstanceId(owner.PluginTypeId), hostServices),
            token).ConfigureAwait(false);
    }

    private async Task<bool> IsHostedElsewhereAsync(RepairsIssueRaisedEvent alert, string poolId, CancellationToken token)
    {
        if (forwarding.DestinationOf(owner.PluginTypeId, poolId) is { } destination)
        {
            await ForwardAsync(destination, alert, token).ConfigureAwait(false);
            return true;
        }

        if (await refusals.ForPooledTypeAsync(owner.PluginTypeId, poolId, token).ConfigureAwait(false) is not { } refusal)
        {
            return false;
        }

        LogNotPoolHost(logger, subscriberType, alert.Code, refusal.Message);
        return true;
    }

    private async Task ForwardAsync(PoolTypeForwardDestination destination, RepairsIssueRaisedEvent alert, CancellationToken token)
    {
        try
        {
            var outcome = await forwarding.DeliverAsync(destination, subscriberType, alert, token).ConfigureAwait(false);
            if (outcome != PoolTypeAlertOutcomes.Queued)
            {
                LogNotForwarded(logger, subscriberType, alert.Code, outcome);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogNotForwarded(logger, subscriberType, alert.Code, CodeOf(exception));
        }
    }

    private async Task<bool> WaitForReplicaAsync(string poolId, CancellationToken token)
    {
        using var bound = new CancellationTokenSource(DeliveryBound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, bound.Token);
        try
        {
            await replicas().WaitForLocalAsync(poolId, linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task ActivateAsync(PooledScope opened, CancellationToken token)
    {
        try
        {
            await opened.CallAsync(
                AlertTargets.Activate,
                new AlertActivateRequest(subscriberType),
                PoolPluginJson.Default.AlertActivateRequest,
                PoolProtocolJson.Default.PoolEmpty,
                PoolDeadlines.Call,
                token).ConfigureAwait(false);
        }
        catch
        {
            await opened.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void Retire(PooledScope ended)
    {
        var closing = Task.Run(async () =>
        {
            try
            {
                await ended.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogRetireFailed(logger, owner.PluginTypeId, subscriberType, exception.GetType().Name);
            }
        }, CancellationToken.None);
        lock (gate)
        {
            retiredScopes.RemoveAll(task => task.IsCompleted);
            retiredScopes.Add(closing);
        }
    }

    private static string CodeOf(Exception exception) => exception switch
    {
        PooledPluginCallException call => call.Code,
        TimeoutException => PoolCallCodes.DeadlineExceeded,
        _ => "unexpected",
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alert queue of the subscriber {Subscriber} of the plugin type {PluginTypeId} is full; the alert of the issue {IssueCode} is dropped.")]
    private static partial void LogQueueFull(ILogger logger, string pluginTypeId, string subscriber, string issueCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool '{PoolId}' published no replica within the delivery bound; the alert of the issue {IssueCode} for the subscriber {Subscriber} of the plugin type {PluginTypeId} is dropped.")]
    private static partial void LogNoReplica(ILogger logger, string pluginTypeId, string subscriber, string issueCode, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alert of the issue {IssueCode} for the subscriber {Subscriber} of the plugin type {PluginTypeId} was forwarded here, but the pool '{PoolId}' is not hosted by this backend right now (it may be restarting); it is dropped and not forwarded again.")]
    private static partial void LogForwardedNotHeld(ILogger logger, string pluginTypeId, string subscriber, string issueCode, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin type {PluginTypeId} is not assigned to a pool, so the alert of the issue {IssueCode} for its subscriber {Subscriber} is dropped.")]
    private static partial void LogNotPlaced(ILogger logger, string pluginTypeId, string subscriber, string issueCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alert of the issue {IssueCode} for the subscriber {Subscriber} was not delivered: {Refusal}")]
    private static partial void LogNotPoolHost(ILogger logger, string subscriber, string issueCode, string refusal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alert of the issue {IssueCode} for the subscriber {Subscriber} was not delivered to the backend that hosts its pool ({Outcome}); it is dropped.")]
    private static partial void LogNotForwarded(ILogger logger, string subscriber, string issueCode, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alert of the issue {IssueCode} was not delivered to the subscriber {Subscriber} of the plugin type {PluginTypeId} (step {Step}: {Code}, {ExceptionType}); it is dropped.")]
    private static partial void LogFailed(ILogger logger, string pluginTypeId, string subscriber, string issueCode, string step, string code, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing an ended scope of the subscriber {Subscriber} of the plugin type {PluginTypeId} failed ({ExceptionType}).")]
    private static partial void LogRetireFailed(ILogger logger, string pluginTypeId, string subscriber, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The delivery loop of the subscriber {Subscriber} of the plugin type {PluginTypeId} ended with a failure ({ExceptionType}).")]
    private static partial void LogPumpFailed(ILogger logger, string pluginTypeId, string subscriber, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} queued alerts of the subscriber {Subscriber} of the plugin type {PluginTypeId} were dropped when its slot was retired.")]
    private static partial void LogDropped(ILogger logger, string pluginTypeId, string subscriber, int count);
}
