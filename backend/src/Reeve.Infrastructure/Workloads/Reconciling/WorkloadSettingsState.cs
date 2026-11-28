namespace Reeve.Infrastructure.Workloads.Reconciling;

public sealed class WorkloadSettingsState(long version)
{
    internal long Version { get; } = version;
}
