using Reeve.Contracts;

namespace Reeve.Domain.Entities;

public sealed class PluginOperation
{
    public const int ReasonLength = 2000;
    public const int ReplicaIdLength = 200;

    private PluginOperation() { }

    public PluginOperation(
        PluginOperationKind kind,
        string pluginTypeId,
        Guid? repositoryId,
        string? fromVersion,
        string? toVersion,
        Guid actorUserId,
        string replicaId,
        DateTimeOffset startedUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(replicaId);
        Kind = kind;
        PluginTypeId = PluginTypeIdForm.Require(pluginTypeId, nameof(pluginTypeId));
        RepositoryId = repositoryId;
        FromVersion = fromVersion;
        ToVersion = toVersion;
        ActorUserId = actorUserId;
        ReplicaId = replicaId;
        StartedUtc = startedUtc;
        ChangedUtc = startedUtc;
    }

    public Guid Id { get; private set; } = Guid.NewGuid();

    public string PluginTypeId { get; private set; } = null!;

    public Guid? RepositoryId { get; private set; }

    public PluginOperationKind Kind { get; private set; }

    public string? FromVersion { get; private set; }

    public string? ToVersion { get; private set; }

    public PluginOperationPhase Phase { get; private set; } = PluginOperationPhase.Installing;

    public string? ReasonCode { get; private set; }

    public string? Reason { get; private set; }

    public Guid ActorUserId { get; private set; }

    public string ReplicaId { get; private set; } = null!;

    public DateTimeOffset StartedUtc { get; private set; }

    public DateTimeOffset ChangedUtc { get; private set; }

    public DateTimeOffset? FinishedUtc { get; private set; }

    public Guid? WorkloadUpdateIntentId { get; private set; }

    public void EnterPool(DateTimeOffset now) => Enter(PluginOperationPhase.CheckingInPool, now);

    public void AwaitContainers(Guid workloadUpdateIntentId, DateTimeOffset now)
    {
        Enter(PluginOperationPhase.UpdatingContainers, now);
        WorkloadUpdateIntentId = workloadUpdateIntentId;
    }

    public void Finish(DateTimeOffset now)
    {
        Enter(PluginOperationPhase.Done, now);
        FinishedUtc = now;
    }

    public void Fail(string reasonCode, string reason, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        Enter(PluginOperationPhase.Failed, now);
        ReasonCode = reasonCode;
        Reason = reason.Length <= ReasonLength ? reason : reason[..ReasonLength];
        FinishedUtc = now;
    }

    private void Enter(PluginOperationPhase phase, DateTimeOffset now)
    {
        if (FinishedUtc is not null)
        {
            throw new InvalidOperationException($"The operation {Id} of plugin '{PluginTypeId}' has ended.");
        }

        Phase = phase;
        ChangedUtc = now;
    }
}
