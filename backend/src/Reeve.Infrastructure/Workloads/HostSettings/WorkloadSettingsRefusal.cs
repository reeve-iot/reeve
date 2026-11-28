using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public static class WorkloadSettingsRefusal
{
    public static void ThrowIfRefused(WorkloadSettingsVerdict verdict, IReadOnlyCollection<WorkloadProviderId>? declaredProviders = null)
    {
        var unavailable = verdict.Blocks.Where(block => block.Code == WorkloadSettingsBlockCodes.TargetNotConfigured).ToList();
        if (declaredProviders is not null && unavailable.FirstOrDefault(block => !declaredProviders.Contains(block.Provider)) is { } undeclared)
        {
            throw new WorkloadProviderNotDeclaredException(undeclared.Provider, declaredProviders);
        }

        if (unavailable.Count > 0)
        {
            throw new WorkloadOrchestratorSettingsValidationException(string.Join(' ', unavailable.Select(block => block.Reason).Distinct()));
        }

        if (WorkloadSettingsBlockedException.FromSwitchBlocks(verdict) is { } switchBlocked)
        {
            throw switchBlocked;
        }

        if (WorkloadProviderInUseException.FromInUseBlocks(verdict) is { } inUse)
        {
            throw inUse;
        }

        var unknown = verdict.Blocks.FirstOrDefault(block => block.Code != WorkloadSettingsBlockCodes.TargetNotConfigured);
        if (unknown is not null)
        {
            throw new WorkloadSettingsRefusedException(unknown.Code, unknown.Reason);
        }
    }
}
