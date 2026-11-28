using Microsoft.Extensions.Logging;
using Reeve.Application.Workloads;
using Reeve.Discovery.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Workloads;

public sealed class WorkloadSelfDiscoveryIngestService(
    IWorkloadInstanceRepository repository,
    IWorkloadReconcileInputsProvider inputsProvider,
    Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore consentStore,
    IWorkloadDiscoveryCandidateSink candidateSink,
    HardwareInventoryIngestor inventoryIngestor,
    ILogger<WorkloadSelfDiscoveryIngestService> logger) : IWorkloadSelfDiscoveryIngestService
{
    private readonly IWorkloadInstanceRepository repository = repository;
    private readonly IWorkloadReconcileInputsProvider inputsProvider = inputsProvider;
    private readonly IWorkloadDiscoveryCandidateSink candidateSink = candidateSink;
    private readonly HardwareInventoryIngestor inventoryIngestor = inventoryIngestor;

    public async Task<WorkloadSelfIngestOutcome> IngestCandidatesAsync(
        Guid instanceId, IReadOnlyList<DiscoveryCandidateEnvelope> candidates, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var (gate, _) = await ResolveConsentAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (gate != WorkloadSelfIngestOutcome.Success)
        {
            return gate;
        }

        foreach (var candidate in candidates)
        {
            if (candidate is null)
            {
                continue;
            }

            candidateSink.TryEnqueue(candidate);
        }

        return WorkloadSelfIngestOutcome.Success;
    }

    public async Task<WorkloadSelfIngestOutcome> IngestInventoryAsync(
        Guid instanceId, IReadOnlyList<HardwareInventoryEnvelope> inventory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inventory);

        var (gate, consented) = await ResolveConsentAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (gate != WorkloadSelfIngestOutcome.Success)
        {
            return gate;
        }

        var outside = 0;
        foreach (var item in inventory)
        {
            if (item is null)
            {
                continue;
            }

            if (!IsInsideConsentedHostPath(item.DevicePath, consented!.HostPaths))
            {
                outside++;
                continue;
            }

            await inventoryIngestor.IngestAsync(item, cancellationToken).ConfigureAwait(false);
        }

        if (outside > 0)
        {
            logger.LogWarning(
                "Hardware inventory from workload {InstanceId}: dropped {Count} record(s) whose device path is not inside a host path the workload was consented to inspect.",
                instanceId, outside);
        }

        return WorkloadSelfIngestOutcome.Success;
    }

    internal static bool IsInsideConsentedHostPath(string? devicePath, IReadOnlySet<string> hostPaths)
    {
        if (string.IsNullOrEmpty(devicePath) || devicePath[0] != '/')
        {
            return false;
        }

        if (devicePath[1..].Split('/').Any(segment => segment is "" or "." or ".."))
        {
            return false;
        }

        foreach (var hostPath in hostPaths)
        {
            var root = hostPath.TrimEnd('/');
            if (root.Length == 0)
            {
                continue;
            }

            if (string.Equals(devicePath, root, StringComparison.Ordinal)
                || (devicePath.StartsWith(root, StringComparison.Ordinal) && devicePath[root.Length] == '/'))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<(WorkloadSelfIngestOutcome Outcome, WorkloadPrivilegeRequirements? Consented)> ResolveConsentAsync(
        Guid instanceId, CancellationToken cancellationToken)
    {
        var instance = await repository.GetByIdAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null || instance.State == WorkloadInstanceState.Terminating)
        {
            return (WorkloadSelfIngestOutcome.NotFound, null);
        }

        var read = await inputsProvider.GetInputsAsync(instance, cancellationToken).ConfigureAwait(false);
        if (read.Refusal is { } refusal)
        {
            logger.LogWarning(
                "Self-discovery ingest for workload {InstanceId} denied: the host refused its bootstrap ({Reason}).",
                instance.Id, refusal);
            return (WorkloadSelfIngestOutcome.NotConsented, null);
        }

        var consented = read.Inputs is null
            ? null
            : await Reeve.Infrastructure.Workloads.Consent.DeploymentConsentReads
                .ConsentedBackendRestRequirementsAsync(consentStore, instance, cancellationToken).ConfigureAwait(false);

        return consented is null
            ? (WorkloadSelfIngestOutcome.NotConsented, null)
            : (WorkloadSelfIngestOutcome.Success, consented);
    }
}
