using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public static class WorkloadSettingsDefaults
{
    public const bool AllowUnpinnedImages = true;

    public static WorkloadOrchestratorSettings Initial() => new() { AllowUnpinnedImages = AllowUnpinnedImages };
}
