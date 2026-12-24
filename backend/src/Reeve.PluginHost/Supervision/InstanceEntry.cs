using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Supervision;

internal enum Want
{
    Wanted,
    Unwanted,
}

internal sealed record InstanceEntry(Want Want, InstanceBuild Build, InstancePhase Phase, InstanceEvent.Ended? EarlyEnd = null, bool SweepKept = false);

internal sealed record Recovery(int Failures, DateTimeOffset Since);

internal abstract record InstancePhase
{
    private InstancePhase()
    {
    }

    public sealed record Absent : InstancePhase;

    public sealed record Starting(int Attempts, InstanceBuild On, bool Moved = false) : InstancePhase;

    public sealed record Running(InstanceState.Running Observed, Recovery? Recovery = null) : InstancePhase;

    public sealed record Confirming(Running Previous, bool ReloadAfter = false, bool Moved = false) : InstancePhase;

    public sealed record Reloading(InstanceBuild On) : InstancePhase;

    public sealed record BackingOff(int Attempts, DateTimeOffset RetryAt, InstanceBuild FailedOn, Fault Fault) : InstancePhase;

    public sealed record Refused(Fault Fault, InstanceBuild OnBuild, DateTimeOffset RetryAt) : InstancePhase;

    public sealed record Stopping(InstancePhase After) : InstancePhase;

    public sealed record Unknown(Fault Fault, InstancePhase After) : InstancePhase;
}
