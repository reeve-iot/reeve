using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Supervision;

internal enum Want
{
    Wanted,
    Held,
    Unwanted,
}

internal sealed record InstanceEntry(Want Want, InstanceBuild Build, InstancePhase Phase);

internal abstract record InstancePhase
{
    private InstancePhase()
    {
    }

    public sealed record Absent : InstancePhase;

    public sealed record Starting(int Attempts, InstanceBuild On) : InstancePhase;

    public sealed record Running(InstanceState.Running Observed, long Incarnation) : InstancePhase;

    public sealed record Reloading(InstanceBuild On) : InstancePhase;

    public sealed record BackingOff(int Attempts, DateTimeOffset RetryAt, long FailedOnVersion, Fault Fault) : InstancePhase;

    public sealed record Refused(Fault Fault, InstanceBuild OnBuild) : InstancePhase;

    public sealed record Stopping : InstancePhase;

    public sealed record StopFailed(Fault Fault) : InstancePhase;
}
