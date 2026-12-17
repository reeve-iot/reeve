using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public static class WorkloadSelection
{
    public static WorkloadOrchestratorConfig Selection(this WorkloadOrchestratorSettings settings) => new()
    {
        Provider = settings.Provider,
        Mirrors = settings.Mirrors,
    };

    public static WorkloadOrchestratorSettings WithSelection(this WorkloadOrchestratorSettings settings, WorkloadOrchestratorConfig selection) =>
        settings with
        {
            Provider = selection.Provider,
            Mirrors = selection.Mirrors,
        };
}
