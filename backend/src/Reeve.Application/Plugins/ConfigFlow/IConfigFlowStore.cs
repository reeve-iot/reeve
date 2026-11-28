using Reeve.Application.Abstractions;

namespace Reeve.Application.Plugins.ConfigFlow;

public interface IConfigFlowStore
{
    Task<ConfigFlowState?> GetAsync(string flowId, CancellationToken ct);

    Task CreateAsync(ConfigFlowState state, CancellationToken ct);

    Task SaveStepAsync(ConfigFlowState state, ReplicaProcess owner, CancellationToken ct);

    Task<bool> ClaimEndAsOwnerAsync(
        string flowId, ReplicaProcess owner, string endClaimKey, string endClaimValue, TimeSpan endClaimTtl, CancellationToken ct);

    Task<FlowOwnerChange> ChangeOwnerAsync(string flowId, ReplicaProcess? from, ReplicaProcess to, CancellationToken ct);

    Task<IReadOnlyList<string>> GetFlowsPastDeadlineAsync(DateTimeOffset now, int limit, CancellationToken ct);

    Task<DateTimeOffset?> GetDeadlineAsync(string flowId, CancellationToken ct);

    Task RemoveDeadlineAsync(string flowId, CancellationToken ct);

    Task DeleteAsync(string flowId, CancellationToken ct);

    Task<bool> TryReserveUserFlowSlotAsync(Guid userId, string flowId, int cap, CancellationToken ct);

    Task ReleaseUserFlowSlotAsync(Guid userId, string flowId, CancellationToken ct);

    Task<long> GetUserFlowCountAsync(Guid userId, CancellationToken ct);

    Task<int> ReconcileUserFlowSlotsAsync(Guid userId, IReadOnlyCollection<string> activeFlowIds, CancellationToken ct);

    Task<IReadOnlyList<string>> GetActiveFlowIdsForUserAsync(Guid userId, CancellationToken ct);
}
