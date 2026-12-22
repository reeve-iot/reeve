using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.Managed;

public static class ManagedWorkloadWrites
{
    public static WorkloadOrchestratorSettings Judged(
        WorkloadOrchestratorSettings proposed, WorkloadOrchestratorSettings stored, IManagedWorkloadSettings managed)
    {
        var judged = proposed;
        if (managed.ProvidersManaged)
        {
            judged = judged with { Providers = stored.Providers, ConfiguredProviders = stored.ConfiguredProviders };
        }

        if (managed.OrchestratorManaged)
        {
            judged = judged.WithSelection(stored.Selection());
        }

        return judged;
    }

    public static WorkloadSettingsParts Writable(IManagedWorkloadSettings managed) =>
        (managed.ProvidersManaged ? WorkloadSettingsParts.None : WorkloadSettingsParts.Providers)
        | (managed.OrchestratorManaged ? WorkloadSettingsParts.None : WorkloadSettingsParts.Selection);
}
