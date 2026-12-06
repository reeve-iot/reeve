using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledTriggerArm(TriggerContext context)
{
    private int stopped;

    public TriggerContext Context => context;

    public bool Stopped => Volatile.Read(ref stopped) != 0;

    public void MarkStopped() => Volatile.Write(ref stopped, 1);
}

internal sealed partial class PooledTriggerArms(
    Func<IPoolReplicas> replicas,
    AutomationTriggerReloader reloader,
    IHostApplicationLifetime lifetime,
    ILogger<PooledTriggerArms> logger)
{
    [SingleNodeState("The trigger arm of each binding this process holds in the pool replica of its binding. A peer replica arms the triggers of its own bindings, and a restarted process starts with none and arms them again when it binds them.")]
    private readonly ConditionalWeakTable<PooledBinding, PooledTriggerArm> arms = [];
    private readonly Lock waitingGate = new();
    [SingleNodeState("The pool ids this process waits for a replica of, each with one waiter that asks for a trigger sync once a replica is published. A peer replica waits for its own pools, and a restarted process starts with none and waits again when a start or an ended scope meets no replica.")]
    private readonly HashSet<string> waiting = new(StringComparer.Ordinal);

    public PooledTriggerArm Add(PooledBinding binding, TriggerContext context)
    {
        var arm = new PooledTriggerArm(context);
        arms.AddOrUpdate(binding, arm);
        return arm;
    }

    public PooledTriggerArm? Find(PooledBinding binding) => arms.TryGetValue(binding, out var arm) ? arm : null;

    public void Remove(PooledBinding binding) => arms.Remove(binding);

    public void AwaitReplica(string poolId)
    {
        bool added;
        lock (waitingGate)
        {
            added = waiting.Add(poolId);
        }

        if (added)
        {
            _ = Task.Run(() => WaitAsync(poolId));
        }
    }

    private async Task WaitAsync(string poolId)
    {
        try
        {
            await replicas().WaitForLocalAsync(poolId, lifetime.ApplicationStopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            Done(poolId);
            return;
        }
        catch (Exception exception)
        {
            Done(poolId);
            LogWaitFailed(logger, poolId, exception);
            return;
        }

        Done(poolId);
        reloader.RequestSyncHere();
    }

    private void Done(string poolId)
    {
        lock (waitingGate)
        {
            waiting.Remove(poolId);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Waiting for a replica of the pool {PoolId} to ask for a trigger sync failed; the next sync pass re-arms lost triggers anyway.")]
    private static partial void LogWaitFailed(ILogger logger, string poolId, Exception exception);
}
