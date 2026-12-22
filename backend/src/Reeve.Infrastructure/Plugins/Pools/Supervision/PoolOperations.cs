using Microsoft.Extensions.Options;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

public enum PoolOperationKind
{
    Stop,
    Start,
    Reload,
}

public abstract record PoolOperation
{
    private PoolOperation()
    {
    }

    public sealed record Accepted : PoolOperation;

    public sealed record Refused(string Code, string Message) : PoolOperation;

    public sealed record Unconfirmed(string Reason) : PoolOperation;

    public sealed record NotPlaced(string Reason) : PoolOperation;

    public sealed record Unreachable(string Reason) : PoolOperation;

    internal sealed record Stale : PoolOperation;
}

internal interface IPoolOperations
{
    Task<PoolOperation> OperateAsync(Guid instanceId, PoolOperationKind kind, CancellationToken cancellationToken);
}

internal sealed class PoolOperations(
    IConfigView<PluginConfig> view,
    Func<IPoolClientRoster> roster,
    Func<IPoolSupervisors> supervisors,
    PooledProxies proxies,
    Func<IPoolObservationSink> sink,
    PoolEnsureSignal signal,
    IPoolSiloLiveness silos,
    IOptions<ClusterOptions> cluster,
    TimeProvider clock) : IPoolOperations
{
    public static readonly TimeSpan DefaultActionBudget = TimeSpan.FromSeconds(55);

    public static readonly TimeSpan Margin = TimeSpan.FromSeconds(2);

    public const string Stale = "instance_stale";

    public TimeSpan Deadline => (cluster.Value.ActionTimeBudget ?? DefaultActionBudget) - Margin;

    public async Task<PoolOperation> OperateAsync(Guid instanceId, PoolOperationKind kind, CancellationToken cancellationToken)
    {
        if (PoolOf(instanceId) is not { } poolId)
        {
            return new PoolOperation.NotPlaced($"The plugin instance {instanceId} runs in no pool.");
        }

        if (roster().Connected().FirstOrDefault(pool => string.Equals(pool.PoolId, poolId, StringComparison.Ordinal)) is not { } connected)
        {
            return kind == PoolOperationKind.Stop && !await silos.AnySiloAliveAsync(poolId, cancellationToken).ConfigureAwait(false)
                ? new PoolOperation.Accepted()
                : new PoolOperation.Unreachable($"The pool {poolId} is not connected to this replica, so nothing was sent.");
        }

        if (kind != PoolOperationKind.Stop && view.TryGet() is null)
        {
            return new PoolOperation.Unreachable("This replica has not read the configuration yet, so nothing was sent.");
        }

        using var limit = new CancellationTokenSource(Deadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            var head = kind == PoolOperationKind.Stop ? await HeadOfRowChangeAsync(instanceId, bound.Token).ConfigureAwait(false) : view.Current.Number;
            var answered = await SendAsync(connected, instanceId, kind, head, bound.Token).ConfigureAwait(false);
            return (kind, answered) switch
            {
                (PoolOperationKind.Stop, PoolOperation.Accepted or PoolOperation.Stale) => await ConfirmStoppedAsync(connected, instanceId, head, bound.Token).ConfigureAwait(false),
                (_, PoolOperation.Accepted) => await ObservedAfterAsync(connected, answered, bound.Token).ConfigureAwait(false),
                _ => answered,
            };
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new PoolOperation.Unconfirmed($"The pool {poolId} did not answer within {Deadline.TotalSeconds:0} seconds; the supervisor carries on.");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            return new PoolOperation.Unconfirmed($"The pool {poolId} could not be reached ({exception.GetType().Name}); whether the operation took effect is not known.");
        }
    }

    private string? PoolOf(Guid instanceId)
    {
        if (view.TryGet() is not { } config)
        {
            return proxies.PoolOf(instanceId);
        }

        return config.Instances.Rows.TryGetValue(instanceId, out var row) && config.Assignments.TryPoolOf(row.PluginTypeId) is { } poolId
            ? poolId
            : proxies.PoolOf(instanceId);
    }

    private async Task<long> HeadOfRowChangeAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var disabled = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        view.Changed += Look;
        try
        {
            Look();
            return await disabled.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            view.Changed -= Look;
        }

        void Look()
        {
            if (view.TryGet() is { } config && !IsEnabled(config, instanceId))
            {
                disabled.TrySetResult(config.Number);
            }
        }
    }

    private static bool IsEnabled(PluginConfig config, Guid instanceId) =>
        config.Instances.Rows.TryGetValue(instanceId, out var row) && row.IsEnabled;

    private async Task<PoolOperation> SendAsync(ConnectedPool pool, Guid instanceId, PoolOperationKind kind, long head, CancellationToken cancellationToken)
    {
        var answer = await supervisors().OperateAsync(pool, instanceId, OperationOf(kind), head, cancellationToken).ConfigureAwait(false);
        if (answer is OperatorAnswer.Stale stale && kind != PoolOperationKind.Stop)
        {
            answer = await supervisors().OperateAsync(pool, instanceId, OperationOf(kind), stale.HeldGeneration, cancellationToken).ConfigureAwait(false);
        }

        return (answer, kind) switch
        {
            (OperatorAnswer.Accepted, _) => new PoolOperation.Accepted(),
            (OperatorAnswer.Stale, PoolOperationKind.Stop) => new PoolOperation.Stale(),
            (OperatorAnswer.Refused { Code: OperatorCodes.Unconfirmed } refused, _) => new PoolOperation.Unconfirmed(refused.Message),
            (OperatorAnswer.Refused refused, PoolOperationKind.Stop) => new PoolOperation.Unconfirmed($"The instance {instanceId} may not have stopped: {refused.Message}"),
            (OperatorAnswer.Refused refused, _) => new PoolOperation.Refused(refused.Code, refused.Message),
            (OperatorAnswer.Stale, _) => new PoolOperation.Refused(Stale, "The configuration of the instance changed while the operation was sent. Try again."),
            _ => throw new InvalidOperationException($"The operator answer {answer.GetType().Name} is not a known case."),
        };
    }

    private async Task<PoolOperation> ConfirmStoppedAsync(ConnectedPool pool, Guid instanceId, long head, CancellationToken cancellationToken)
    {
        var observed = await ObserveAsync(pool, cancellationToken).ConfigureAwait(false);
        if (observed.Generation < head && await EnsuredAtAsync(pool.PoolId, head, cancellationToken).ConfigureAwait(false))
        {
            observed = await ObserveAsync(pool, cancellationToken).ConfigureAwait(false);
        }

        while (StateIn(observed, instanceId) is InstanceState.Stopping)
        {
            await Task.Delay(PoolInstanceReconciler.SettleInterval, clock, cancellationToken).ConfigureAwait(false);
            observed = await ObserveAsync(pool, cancellationToken).ConfigureAwait(false);
        }

        var stopped = observed.Generation >= head
            && StateIn(observed, instanceId) switch
            {
                null or InstanceState.Stopped => true,
                InstanceState.Failed failed => !InstanceFaults.IsUnknownOutcome(failed.Fault.Code),
                _ => false,
            };
        return stopped
            ? new PoolOperation.Accepted()
            : new PoolOperation.Unconfirmed($"The instance {instanceId} is not known to have stopped in its pool; the supervisor carries on.");
    }

    private static InstanceState? StateIn(PoolObserved observed, Guid instanceId) =>
        observed.Instances.FirstOrDefault(instance => instance.InstanceId == instanceId)?.State;

    private async Task<PoolOperation> ObservedAfterAsync(ConnectedPool pool, PoolOperation answered, CancellationToken cancellationToken)
    {
        await ObserveAsync(pool, cancellationToken).ConfigureAwait(false);
        return answered;
    }

    private async Task<bool> EnsuredAtAsync(string poolId, long head, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(PoolInstanceReconciler.EnsureDeadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        signal.Notify();
        try
        {
            await proxies.WhenObservedAtAsync(poolId, head, bound.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<PoolObserved> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken)
    {
        var observed = await supervisors().ObserveAsync(pool, cancellationToken).ConfigureAwait(false);
        proxies.Apply(pool.PoolId, observed);
        sink().Apply(pool.PoolId, observed);
        return observed;
    }

    private static InstanceOperation OperationOf(PoolOperationKind kind) => kind switch
    {
        PoolOperationKind.Stop => new InstanceOperation.Stop(),
        PoolOperationKind.Start => new InstanceOperation.Start(),
        PoolOperationKind.Reload => new InstanceOperation.Reload(),
        _ => throw new InvalidOperationException($"The pool operation {kind} is not a known case."),
    };
}
