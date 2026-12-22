using System.Runtime.CompilerServices;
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
