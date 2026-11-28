using Reeve.Discovery.Contracts;

namespace Reeve.Infrastructure.Workloads;

public interface IWorkloadSelfDiscoveryIngestService
{
    Task<WorkloadSelfIngestOutcome> IngestCandidatesAsync(
        Guid instanceId, IReadOnlyList<DiscoveryCandidateEnvelope> candidates, CancellationToken cancellationToken = default);

    Task<WorkloadSelfIngestOutcome> IngestInventoryAsync(
        Guid instanceId, IReadOnlyList<HardwareInventoryEnvelope> inventory, CancellationToken cancellationToken = default);
}

public enum WorkloadSelfIngestOutcome
{
    Success = 0,

    NotFound = 1,

    NotConsented = 2,
}
