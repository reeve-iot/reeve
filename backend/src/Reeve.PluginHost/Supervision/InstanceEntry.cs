using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Supervision;

internal enum Want
{
    Wanted,
    Held,
    Unwanted,
}

internal sealed record InstanceEntry(Want Want, InstanceBuild Build, InstancePhase Phase, long Generation = 0, long HeldAt = 0);

internal abstract record InstancePhase
{
    private InstancePhase()
    {
    }

    public sealed record Absent : InstancePhase;

    public sealed record Starting(int Attempts, InstanceBuild On, long At, bool Moved = false) : InstancePhase;

    public sealed record Running(InstanceState.Running Observed) : InstancePhase;

    public sealed record Confirming(Running Previous, bool ReloadAfter = false, bool Moved = false) : InstancePhase;

    public sealed record Reloading(InstanceBuild On, long At) : InstancePhase;

    public sealed record BackingOff(int Attempts, DateTimeOffset RetryAt, long FailedOnVersion, Fault Fault) : InstancePhase;

    public sealed record Refused(Fault Fault, InstanceBuild OnBuild, long At) : InstancePhase;

    public sealed record Stopping(InstancePhase After) : InstancePhase;

    public sealed record Unknown(Fault Fault, InstancePhase After) : InstancePhase;
}
