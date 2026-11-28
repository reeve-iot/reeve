using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public interface IWorkloadCommandStore
{
    Task CreateAsync(WorkloadCommand command, CancellationToken cancellationToken = default);

    Task<WorkloadCommand?> GetAsync(Guid commandId, CancellationToken cancellationToken = default);

    Task<WorkloadCommand?> GetByCorrelationAsync(Guid instanceId, Guid correlationId, CancellationToken cancellationToken = default);

    Task<PendingWorkloadCommands> GetPendingForInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default);

    Task<int> ExpireOverdueAsync(Guid instanceId, CancellationToken cancellationToken = default);

    Task<bool> TryClaimForDeliveryAsync(Guid commandId, CancellationToken cancellationToken = default);

    Task<int> FailSentToSessionAsync(Guid instanceId, Guid sessionId, string error, string errorCode, DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<bool> MarkSentAsync(Guid commandId, Guid sessionId, CancellationToken cancellationToken = default);

    Task<bool> TryMarkDeliveryFailedAsync(Guid commandId, string error, DateTimeOffset nowUtc, CancellationToken cancellationToken = default);

    Task<bool> UpdateAsync(WorkloadCommand command, CancellationToken cancellationToken = default);

    Task ScrubAsync(Guid commandId, CancellationToken cancellationToken = default);

    Task<int> DeleteStaleAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default);
}

public sealed record PendingWorkloadCommands(IReadOnlyList<WorkloadCommand> Deliverable, IReadOnlyList<WorkloadCommand> Unreadable);
