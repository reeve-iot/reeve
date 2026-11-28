namespace Reeve.Application.Workloads;

public sealed class WorkloadProviderSwitchPendingException(WorkloadProviderSwitchPending pending)
    : Exception($"The deployment declares the workload provider '{pending.DeclaredTarget}' but the active provider is '{pending.ActiveProvider ?? "none"}'; the switch has to complete first.")
{
    public const string ErrorCode = "provider_switch_pending";

    public WorkloadProviderSwitchPending Pending { get; } = pending;
}
