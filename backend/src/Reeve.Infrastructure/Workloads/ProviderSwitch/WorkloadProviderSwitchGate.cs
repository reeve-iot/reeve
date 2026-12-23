using Microsoft.Extensions.Configuration;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Infrastructure.Workloads.ManagedState;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.ProviderSwitch;

public sealed class WorkloadProviderSwitchGate(
    IConfiguration configuration,
    IManagedWorkloadSettings managed,
    IWorkloadOrchestratorSettingsService settings,
    IOpenAlertReader openAlerts) : IWorkloadProviderSwitchGate
{
    public async Task<WorkloadProviderSwitchPending?> ReadAsync(CancellationToken cancellationToken)
    {
        var declared = managed.OrchestratorManaged;
        if (!declared) return null;
        var effective = (await settings.GetAsync(cancellationToken).ConfigureAwait(false)).EffectiveProvider;
        if (WorkloadProviderSwitchDecision.PendingTarget(declared, configuration[WorkloadManagedSections.DeclaredProviderPath], effective) is not { } target) return null;
        var pending = (await PendingDeclarations.ReadAsync(openAlerts, cancellationToken).ConfigureAwait(false))
            .GetValueOrDefault(FeatureKeys.WorkloadOrchestrator);
        return new WorkloadProviderSwitchPending(
            target.Value, effective.IsEmpty ? null : effective.Value, pending?.Code, pending?.Reason, pending?.PendingSinceUtc);
    }

    public async Task EnsureNoneAsync(CancellationToken cancellationToken)
    {
        if (await ReadAsync(cancellationToken).ConfigureAwait(false) is { } pending)
            throw new WorkloadProviderSwitchPendingException(pending);
    }
}
