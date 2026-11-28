using Microsoft.Extensions.Configuration;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Infrastructure.Workloads.ManagedState;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.ProviderSwitch;

public sealed class WorkloadProviderSwitchGate(
    IConfiguration configuration,
    IManagedWorkloadSettings managed,
    IWorkloadOrchestratorSettingsService settings,
    IAppliedSnapshotStatusReader statusReader) : IWorkloadProviderSwitchGate
{
    public async Task<WorkloadProviderSwitchPending?> ReadAsync(CancellationToken cancellationToken)
    {
        var declared = managed.OrchestratorManaged;
        if (!declared) return null;
        WorkloadProviderId effective = default;
        string? notServedReason = null;
        try
        {
            effective = (await settings.GetAsync(cancellationToken).ConfigureAwait(false)).EffectiveProvider;
        }
        catch (ManagedWorkloadSettingsNotServedException notServed)
        {
            notServedReason = notServed.Reason;
        }

        if (WorkloadProviderSwitchDecision.PendingTarget(declared, configuration[WorkloadManagedSections.DeclaredProviderPath], effective) is not { } target) return null;
        var head = (await statusReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => string.Equals(item.Feature, FeatureKeys.WorkloadOrchestrator, StringComparison.Ordinal));
        return new WorkloadProviderSwitchPending(
            target.Value, effective.IsEmpty ? null : effective.Value, head?.PendingCode, head?.PendingReason ?? notServedReason, head?.PendingSinceUtc);
    }

    public async Task EnsureNoneAsync(CancellationToken cancellationToken)
    {
        if (await ReadAsync(cancellationToken).ConfigureAwait(false) is { } pending)
            throw new WorkloadProviderSwitchPendingException(pending);
    }
}
