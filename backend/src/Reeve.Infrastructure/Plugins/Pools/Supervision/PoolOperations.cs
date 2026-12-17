using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;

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
    IClusterGenerations generations,
    Func<IPoolClientRoster> roster,
    Func<IPoolSupervisors> supervisors,
    PooledProxies proxies,
    Func<IPoolObservationSink> sink,
    TimeProvider clock) : IPoolOperations
{
    public static readonly TimeSpan Deadline = PoolForwardBudget.Reload;

    public const string Stale = "instance_stale";

    public async Task<PoolOperation> OperateAsync(Guid instanceId, PoolOperationKind kind, CancellationToken cancellationToken)
    {
        if (generations.Current is not { } generation)
        {
            return new PoolOperation.Unreachable("This replica has not committed a generation yet.");
        }

        var inputs = DesiredInputs.Of(generation);
        if (!inputs.Instances.Rows.TryGetValue(instanceId, out var row) || inputs.Assignments.TryPoolOf(row.PluginTypeId) is not { } poolId)
        {
            return new PoolOperation.NotPlaced($"The plugin instance {instanceId} runs in no pool.");
        }

        if (roster().Connected().FirstOrDefault(pool => string.Equals(pool.PoolId, poolId, StringComparison.Ordinal)) is not { } connected)
        {
            return new PoolOperation.Unreachable($"The pool {poolId} is not connected to this replica.");
        }

        using var limit = new CancellationTokenSource(Deadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            var answered = await SendAsync(connected, instanceId, kind, generation.Head, bound.Token).ConfigureAwait(false);
            return answered is PoolOperation.Accepted && kind == PoolOperationKind.Stop
                ? await ConfirmStoppedAsync(connected, instanceId, bound.Token).ConfigureAwait(false)
                : answered;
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

    private async Task<PoolOperation> SendAsync(ConnectedPool pool, Guid instanceId, PoolOperationKind kind, long head, CancellationToken cancellationToken)
    {
        var answer = await supervisors().OperateAsync(pool, instanceId, OperationOf(kind), head, cancellationToken).ConfigureAwait(false);
        if (answer is OperatorAnswer.Stale && generations.Current is { } current)
        {
            answer = await supervisors().OperateAsync(pool, instanceId, OperationOf(kind), current.Head, cancellationToken).ConfigureAwait(false);
        }

        return answer switch
        {
            OperatorAnswer.Accepted => new PoolOperation.Accepted(),
            OperatorAnswer.Refused refused => new PoolOperation.Refused(refused.Code, refused.Message),
            OperatorAnswer.Stale => new PoolOperation.Refused(Stale, "The configuration of the instance changed while the operation was sent. Try again."),
            _ => throw new InvalidOperationException($"The operator answer {answer.GetType().Name} is not a known case."),
        };
    }

    private async Task<PoolOperation> ConfirmStoppedAsync(ConnectedPool pool, Guid instanceId, CancellationToken cancellationToken)
    {
        var observed = await supervisors().ObserveAsync(pool, cancellationToken).ConfigureAwait(false);
        proxies.Apply(pool.PoolId, observed);
        sink().Apply(pool.PoolId, observed);
        return observed.Instances.FirstOrDefault(instance => instance.InstanceId == instanceId)?.State is null or InstanceState.Stopped or InstanceState.Failed
            ? new PoolOperation.Accepted()
            : new PoolOperation.Unconfirmed($"The instance {instanceId} still runs in its pool after the stop; the supervisor carries on.");
    }

    private static InstanceOperation OperationOf(PoolOperationKind kind) => kind switch
    {
        PoolOperationKind.Stop => new InstanceOperation.Stop(),
        PoolOperationKind.Start => new InstanceOperation.Start(),
        PoolOperationKind.Reload => new InstanceOperation.Reload(),
        _ => throw new InvalidOperationException($"The pool operation {kind} is not a known case."),
    };
}
