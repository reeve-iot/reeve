using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.ProviderSwitch;

public static class WorkloadProviderSwitchDecision
{
    public static WorkloadProviderId? PendingTarget(bool orchestratorDeclared, string? declaredProvider, WorkloadProviderId effective)
    {
        if (!orchestratorDeclared || !WorkloadProviderId.TryParse(declaredProvider?.Trim(), out var target)) return null;
        return target != effective ? target : null;
    }
}
