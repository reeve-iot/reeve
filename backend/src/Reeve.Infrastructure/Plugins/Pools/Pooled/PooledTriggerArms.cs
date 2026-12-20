using System.Runtime.CompilerServices;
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

internal sealed class PooledTriggerArms
{
    [SingleNodeState("The trigger arm of each binding this process holds in the pool of its binding. A peer replica arms the triggers of its own bindings, and a restarted process starts with none and arms them again when it binds them.")]
    private readonly ConditionalWeakTable<PooledBinding, PooledTriggerArm> arms = [];

    public PooledTriggerArm Add(PooledBinding binding, TriggerContext context)
    {
        var arm = new PooledTriggerArm(context);
        arms.AddOrUpdate(binding, arm);
        return arm;
    }

    public PooledTriggerArm? Find(PooledBinding binding) => arms.TryGetValue(binding, out var arm) ? arm : null;

    public void Remove(PooledBinding binding) => arms.Remove(binding);
}
