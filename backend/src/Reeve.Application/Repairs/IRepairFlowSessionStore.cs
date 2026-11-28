using Reeve.Application.Abstractions;

namespace Reeve.Application.Repairs;

public interface IRepairFlowSessionStore
{
    Task<RepairFlowSession?> GetAsync(string flowId, CancellationToken cancellationToken);

    Task CreateAsync(RepairFlowSession session, CancellationToken cancellationToken);

    Task SetAsync(RepairFlowSession session, ReplicaProcess owner, CancellationToken cancellationToken);

    Task<FlowOwnerChange> ChangeOwnerAsync(string flowId, ReplicaProcess? from, ReplicaProcess to, CancellationToken cancellationToken);

    Task RemoveAsOwnerAsync(string flowId, ReplicaProcess owner, CancellationToken cancellationToken);

    Task RemoveAsync(string flowId, CancellationToken cancellationToken);
}

public sealed record RepairFlowSession
{
    public required string FlowId { get; init; }
    public required Guid UserId { get; init; }
    public required Guid IssueId { get; init; }
    public required Guid PluginInstanceId { get; init; }
    public required string PluginTypeId { get; init; }
    public required string RepairFlowId { get; init; }
    public required string CurrentStepId { get; init; }

    public required Dictionary<string, Dictionary<string, object?>> PriorStepAnswers { get; init; }

    public Dictionary<string, HashSet<string>>? SensitiveFieldsByStep { get; init; }

    public required DateTimeOffset LastTouchedAtUtc { get; init; }

    public ReplicaProcess? Owner { get; init; }
}
