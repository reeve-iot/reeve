using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.Managed;

public static class ManagedWorkloadWrites
{
    public static WorkloadOrchestratorSettings Judged(
        WorkloadOrchestratorSettings proposed, WorkloadOrchestratorSettings served, IManagedWorkloadSettings managed)
    {
        var judged = proposed;
        if (managed.ProvidersManaged)
        {
            judged = judged with { Providers = served.Providers, ConfiguredProviders = served.ConfiguredProviders };
        }

        if (managed.OrchestratorManaged)
        {
            judged = judged with
            {
                Provider = served.Provider,
                AllowUnpinnedImages = served.AllowUnpinnedImages,
                Mirrors = served.Mirrors,
            };
        }

        return judged;
    }

    public static WorkloadSettingsParts Writable(IManagedWorkloadSettings managed) =>
        (managed.ProvidersManaged ? WorkloadSettingsParts.None : WorkloadSettingsParts.Providers)
        | (managed.OrchestratorManaged ? WorkloadSettingsParts.None : WorkloadSettingsParts.Selection);
}
