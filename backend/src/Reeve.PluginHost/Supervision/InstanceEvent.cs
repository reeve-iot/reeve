using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Supervision;

internal abstract record InstanceEvent
{
    private InstanceEvent()
    {
    }

    public sealed record Desire(InstanceBuild Build, long Generation) : InstanceEvent;

    public sealed record Dismiss : InstanceEvent;

    public sealed record Sweep : InstanceEvent;

    public sealed record OperatorStop(long Generation) : InstanceEvent;

    public sealed record OperatorStart : InstanceEvent;

    public sealed record OperatorReload : InstanceEvent;

    public sealed record Moved(long Incarnation) : InstanceEvent;

    public sealed record StartSettled(InstanceState Result) : InstanceEvent;

    public sealed record StopSettled(Fault? Failure) : InstanceEvent;
}

internal abstract record InstanceEffect
{
    private InstanceEffect()
    {
    }

    public sealed record Start(InstanceBuild Build, long Generation) : InstanceEffect;

    public sealed record Reload(InstanceBuild Build, long Generation) : InstanceEffect;

    public sealed record Stop : InstanceEffect;
}

internal readonly record struct InstanceStep(InstanceEntry? Entry, IReadOnlyList<InstanceEffect> Effects);
