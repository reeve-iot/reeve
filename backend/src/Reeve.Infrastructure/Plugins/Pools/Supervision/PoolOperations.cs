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
}

internal interface IPoolOperations
{
    Task<PoolOperation> OperateAsync(Guid instanceId, PoolOperationKind kind, CancellationToken cancellationToken);
}

internal sealed class PoolOperations(
    IConfigView<PluginConfig> config,
    Func<IPoolClientRoster> roster,
    Func<IPoolSupervisors> supervisors,
    IPoolApplies applies,
    PooledProxies proxies,
    Func<IPoolObservationSink> sink,
    IPoolSiloLiveness silos,
    IOptions<ClusterOptions> cluster,
    TimeProvider clock) : IPoolOperations
{
    public static readonly TimeSpan DefaultActionBudget = TimeSpan.FromSeconds(55);

    public static readonly TimeSpan Margin = TimeSpan.FromSeconds(2);

    public TimeSpan Deadline => (cluster.Value.ActionTimeBudget ?? DefaultActionBudget) - Margin;

    public async Task<PoolOperation> OperateAsync(Guid instanceId, PoolOperationKind kind, CancellationToken cancellationToken)
    {
        if ((config.TryGet()?.PoolOf(instanceId) ?? proxies.PoolOf(instanceId)) is not { } poolId)
        {
            return new PoolOperation.NotPlaced($"The plugin instance {instanceId} runs in no pool.");
        }

        if (roster().Connected().FirstOrDefault(pool => string.Equals(pool.PoolId, poolId, StringComparison.Ordinal)) is not { } connected)
        {
            return kind == PoolOperationKind.Stop && !await silos.AnySiloAliveAsync(poolId, cancellationToken).ConfigureAwait(false)
                ? new PoolOperation.Accepted()
                : NotConnected(poolId);
        }

        using var limit = new CancellationTokenSource(Deadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            return kind switch
            {
                PoolOperationKind.Stop => await StopAsync(connected, instanceId, bound.Token).ConfigureAwait(false),
                PoolOperationKind.Start => await SendAsync(connected, instanceId, new InstanceOperation.Start(), bound.Token).ConfigureAwait(false),
                PoolOperationKind.Reload => await SendAsync(connected, instanceId, new InstanceOperation.Reload(), bound.Token).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"The pool operation {kind} is not a known case."),
            };
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new PoolOperation.Unconfirmed($"The pool {poolId} did not finish within {Deadline.TotalSeconds:0} seconds; the supervisor carries on.");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            return new PoolOperation.Unconfirmed($"The pool {poolId} could not be reached ({exception.GetType().Name}); whether the operation took effect is not known.");
        }
    }

    private static PoolOperation.Unreachable NotConnected(string poolId) =>
        new($"The pool {poolId} is not connected to this replica, so nothing was sent.");

    private async Task<PoolOperation> StopAsync(ConnectedPool pool, Guid instanceId, CancellationToken cancellationToken)
    {
        if (await applies.ApplyAsync(pool.PoolId, cancellationToken).ConfigureAwait(false) is not PoolApplied.Observed applied)
        {
            return NotConnected(pool.PoolId);
        }

        var observed = applied.Observation;
        while (true)
        {
            switch (observed.Instances.FirstOrDefault(instance => instance.InstanceId == instanceId)?.State)
            {
                case null or InstanceState.Stopped:
                    return new PoolOperation.Accepted();
                case InstanceState.Failed { Fault: var fault } when fault.Code == InstanceFaults.StopFailed || InstanceFaults.IsUnknownOutcome(fault.Code):
                    return new PoolOperation.Unconfirmed($"The instance {instanceId} may not have stopped: {fault.Message}");
                default:
                    await Task.Delay(PoolInstanceReconciler.SettleInterval, clock, cancellationToken).ConfigureAwait(false);
                    observed = await ObserveAsync(pool, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task<PoolOperation> SendAsync(ConnectedPool pool, Guid instanceId, InstanceOperation operation, CancellationToken cancellationToken)
    {
        var answer = await supervisors().OperateAsync(pool, instanceId, operation, cancellationToken).ConfigureAwait(false);
        await ObserveAsync(pool, cancellationToken).ConfigureAwait(false);
        return answer switch
        {
            OperatorAnswer.Accepted => new PoolOperation.Accepted(),
            OperatorAnswer.Refused { Code: OperatorCodes.Unconfirmed } refused => new PoolOperation.Unconfirmed(refused.Message),
            OperatorAnswer.Refused refused => new PoolOperation.Refused(refused.Code, refused.Message),
            _ => throw new InvalidOperationException($"The operator answer {answer.GetType().Name} is not a known case."),
        };
    }

    private async Task<PoolObserved> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken)
    {
        var observed = await supervisors().ObserveAsync(pool, cancellationToken).ConfigureAwait(false);
        proxies.Apply(pool.PoolId, observed);
        sink().Apply(pool.PoolId, observed);
        return observed;
    }
}
