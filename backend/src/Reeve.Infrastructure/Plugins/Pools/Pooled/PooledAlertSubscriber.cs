using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Grains;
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

internal sealed partial class PooledAlertSubscriber(
    PooledPartsOwner owner,
    string subscriberType,
    IPluginHostServices hostServices,
    ITypeScopes scopes,
    IPoolAssignments assignments,
    Func<IPoolClientRoster> roster,
    Func<IPoolObserverRegistrations> registrations,
    TimeProvider time,
    ILogger logger) : ISystemAlertSubscriber, IAsyncDisposable
{
    public const int MaxQueued = 64;

    public static readonly TimeSpan DeliveryBound = PoolDeadlines.Call;

    public static readonly TimeSpan EnsureInterval = TimeSpan.FromSeconds(30);

    private readonly Channel<RepairsIssueRaisedEvent> queue = Channel.CreateBounded<RepairsIssueRaisedEvent>(
        new BoundedChannelOptions(MaxQueued) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim scopeGate = new(1, 1);
    private readonly Lock gate = new();
    private readonly List<Task> retiredScopes = [];
    private PooledScope? scope;
    private Task? pump;
    private Task? ensuring;
    private string? lastEnsureFailure;
    private int disposed;

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        if (TryQueue(alert) == AlertQueueResult.Full)
        {
            LogQueueFull(logger, owner.PluginTypeId, subscriberType, alert.Code);
        }

        return Task.CompletedTask;
    }

    internal AlertQueueResult TryQueue(RepairsIssueRaisedEvent alert)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return AlertQueueResult.Retired;
        }

        if (!queue.Writer.TryWrite(alert))
        {
            return Volatile.Read(ref disposed) == 0 ? AlertQueueResult.Full : AlertQueueResult.Retired;
        }

        StartPump();
        return AlertQueueResult.Queued;
    }

    public void StartEnsuring()
    {
        lock (gate)
        {
            ensuring ??= Volatile.Read(ref disposed) != 0 ? Task.CompletedTask : Task.Run(() => EnsureLoopAsync(stopping.Token), CancellationToken.None);
        }
    }

    internal async Task EnsureAsync(CancellationToken token)
    {
        try
        {
            await scopeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await ScopeAsync(token).ConfigureAwait(false);
            }
            finally
            {
                scopeGate.Release();
            }

            lastEnsureFailure = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (PooledPluginCallException exception) when (exception.UnsettledPoolId is not null)
        {
        }
        catch (Exception exception)
        {
            var code = CodeOf(exception);
            if (!string.Equals(lastEnsureFailure, code, StringComparison.Ordinal))
            {
                lastEnsureFailure = code;
                LogEnsureFailed(logger, owner.PluginTypeId, subscriberType, code, exception.GetType().Name);
            }
        }
    }

    private async Task EnsureLoopAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(EnsureInterval, time);
            do
            {
                await EnsureAsync(token).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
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
        Task? ensure;
        lock (gate)
        {
            running = pump;
            ensure = ensuring;
        }

        if (ensure is not null)
        {
            await ensure.ConfigureAwait(false);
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
        scopeGate.Dispose();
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
                while (queue.Reader.TryRead(out var alert))
                {
                    token.ThrowIfCancellationRequested();
                    await DeliverAsync(alert, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task DeliverAsync(RepairsIssueRaisedEvent alert, CancellationToken token)
    {
        var step = "open";
        try
        {
            await scopeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var scopeGone = false;
                var waited = false;
                while (true)
                {
                    step = "open";
                    try
                    {
                        if (await ScopeAsync(token).ConfigureAwait(false) is not { } current)
                        {
                            LogNotPlaced(logger, owner.PluginTypeId, subscriberType, alert.Code);
                            return;
                        }

                        step = "deliver";
                        try
                        {
                            await current.CallAsync(
                                AlertTargets.Deliver,
                                new AlertDeliveryRequest(alert),
                                PoolPluginJson.Default.AlertDeliveryRequest,
                                PoolProtocolJson.Default.PoolEmpty,
                                DeliveryBound,
                                token).ConfigureAwait(false);
                            return;
                        }
                        catch (PooledPluginCallException exception) when (exception.Code == PluginCallCodes.InstanceUnknown && !scopeGone)
                        {
                            scopeGone = true;
                            Discard(current);
                        }
                    }
                    catch (PooledPluginCallException exception) when (exception.UnsettledPoolId is not null && !waited)
                    {
                        waited = true;
                        if (!await WaitForPoolAsync(token).ConfigureAwait(false))
                        {
                            throw;
                        }
                    }
                }
            }
            finally
            {
                scopeGate.Release();
            }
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

    private async Task<PooledScope?> ScopeAsync(CancellationToken token)
    {
        if (scope is { } held)
        {
            if (!Misplaced(held) && await held.ProbeAsync(token).ConfigureAwait(false) is not ScopeState.Gone)
            {
                return held;
            }

            Discard(held);
        }

        if (assignments.PoolOf(owner.PluginTypeId) is null)
        {
            return null;
        }

        var opened = await scopes.OpenAsync(
            owner.ScopeRequest(PluginExtensionGrantScope.DeriveInstanceId(owner.PluginTypeId), hostServices) with { Kind = ScopeKind.AlertSubscriber },
            token).ConfigureAwait(false);
        await ActivateAsync(opened, token).ConfigureAwait(false);
        scope = opened;
        return opened;
    }

    private async Task<bool> WaitForPoolAsync(CancellationToken token)
    {
        using var bound = new CancellationTokenSource(DeliveryBound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, bound.Token);
        try
        {
            var connection = roster().NextConnectionAsync(linked.Token);
            if (assignments.PoolOf(owner.PluginTypeId) is not { } poolId || roster().Connected()?.Any(connected => connected.PoolId == poolId) != true)
            {
                await connection.ConfigureAwait(false);
            }

            await registrations().RegisterNowAsync(linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return false;
        }
    }

    private bool Misplaced(PooledScope held) =>
        assignments.PoolOf(owner.PluginTypeId) is { } placed && !string.Equals(placed, held.PoolId, StringComparison.Ordinal);

    private void Discard(PooledScope ended)
    {
        scope = null;
        Retire(ended);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The ensure of the subscriber {Subscriber} of the plugin type {PluginTypeId} failed ({Code}, {ExceptionType}); the next ensure tries again and the failure is logged again only when its code changes.")]
    private static partial void LogEnsureFailed(ILogger logger, string pluginTypeId, string subscriber, string code, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin type {PluginTypeId} is not assigned to a pool, so the alert of the issue {IssueCode} for its subscriber {Subscriber} is dropped.")]
    private static partial void LogNotPlaced(ILogger logger, string pluginTypeId, string subscriber, string issueCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alert of the issue {IssueCode} was not delivered to the subscriber {Subscriber} of the plugin type {PluginTypeId} (step {Step}: {Code}, {ExceptionType}); it is dropped.")]
    private static partial void LogFailed(ILogger logger, string pluginTypeId, string subscriber, string issueCode, string step, string code, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Closing an ended scope of the subscriber {Subscriber} of the plugin type {PluginTypeId} failed ({ExceptionType}).")]
    private static partial void LogRetireFailed(ILogger logger, string pluginTypeId, string subscriber, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The delivery loop of the subscriber {Subscriber} of the plugin type {PluginTypeId} ended with a failure ({ExceptionType}).")]
    private static partial void LogPumpFailed(ILogger logger, string pluginTypeId, string subscriber, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} queued alerts of the subscriber {Subscriber} of the plugin type {PluginTypeId} were dropped when its slot was retired.")]
    private static partial void LogDropped(ILogger logger, string pluginTypeId, string subscriber, int count);
}
