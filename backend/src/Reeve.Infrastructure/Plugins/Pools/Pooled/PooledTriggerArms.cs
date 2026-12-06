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
    [SingleNodeState("The trigger arm of each binding this process holds in its own pool replica. A peer replica arms the triggers of its own bindings, and a restarted process starts with none and arms them again when it binds them.")]
    private readonly ConditionalWeakTable<PooledBinding, PooledTriggerArm> arms = [];
    private int waiting;

    public PooledTriggerArm Add(PooledBinding binding, TriggerContext context)
    {
        var arm = new PooledTriggerArm(context);
        arms.AddOrUpdate(binding, arm);
        return arm;
    }

    public PooledTriggerArm? Find(PooledBinding binding) => arms.TryGetValue(binding, out var arm) ? arm : null;

    public void Remove(PooledBinding binding) => arms.Remove(binding);

    public void AwaitReplica()
    {
        if (Interlocked.CompareExchange(ref waiting, 1, 0) == 0)
        {
            _ = Task.Run(WaitAsync);
        }
    }

    private async Task WaitAsync()
    {
        try
        {
            await replicas().WaitForLocalAsync(PoolIds.Default, lifetime.ApplicationStopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            Volatile.Write(ref waiting, 0);
            return;
        }
        catch (Exception exception)
        {
            Volatile.Write(ref waiting, 0);
            LogWaitFailed(logger, exception);
            return;
        }

        Volatile.Write(ref waiting, 0);
        reloader.RequestSyncHere();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Waiting for a pool replica to ask for a trigger sync failed; the next sync pass re-arms lost triggers anyway.")]
    private static partial void LogWaitFailed(ILogger logger, Exception exception);
}
