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
        DateTimeOffset startedUtc,
        bool isSubscriptionAttempt = false)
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
        IsSubscriptionAttempt = isSubscriptionAttempt;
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

    public Guid[] WorkloadUpdateIntentIds { get; private set; } = [];

    public Guid? WorkloadUpdateIntentId => WorkloadUpdateIntentIds.Length > 0 ? WorkloadUpdateIntentIds[0] : null;

    public PluginOperationCandidate? Candidate { get; private set; }

    public DateTimeOffset? CommittedUtc { get; private set; }

    public DateTimeOffset? AbandonRequestedUtc { get; private set; }

    public bool IsSubscriptionAttempt { get; private set; }

    public PluginOperationOutcome? Outcome { get; private set; }

    public bool HasMovedSince(PluginOperation seen)
    {
        ArgumentNullException.ThrowIfNull(seen);
        return Phase != seen.Phase
            || CommittedUtc != seen.CommittedUtc
            || AbandonRequestedUtc != seen.AbandonRequestedUtc
            || !WorkloadUpdateIntentIds.SequenceEqual(seen.WorkloadUpdateIntentIds);
    }

    public void EnterPool(DateTimeOffset now)
    {
        Require(CommittedUtc is null && Phase is PluginOperationPhase.Installing or PluginOperationPhase.CheckingInPool, "enter the pool check");
        Move(PluginOperationPhase.CheckingInPool, now);
    }

    public void StartContainerUpdate(PluginOperationCandidate candidate, IReadOnlyList<Guid> intentIds, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(intentIds);
        if (intentIds.Count == 0 || intentIds.Distinct().Count() != intentIds.Count || intentIds.Contains(Guid.Empty))
        {
            throw new ArgumentException("A container update needs distinct intent ids.", nameof(intentIds));
        }

        Require(CommittedUtc is null && Phase == PluginOperationPhase.CheckingInPool, "start a container update");
        Candidate = candidate;
        WorkloadUpdateIntentIds = [.. intentIds];
        Move(PluginOperationPhase.UpdatingContainers, now);
    }

    public void Commit(DateTimeOffset now)
    {
        Require(
            CommittedUtc is null && Phase switch
            {
                PluginOperationPhase.CheckingInPool => true,
                PluginOperationPhase.UpdatingContainers => Candidate is not null,
                _ => false,
            },
            "commit");
        CommittedUtc = now;
        ChangedUtc = now;
    }

    public void RequestAbandon(DateTimeOffset now)
    {
        Require(Phase == PluginOperationPhase.UpdatingContainers, "record an abandon request");
        AbandonRequestedUtc ??= now;
        ChangedUtc = now;
    }

    public void Conclude(PluginOperationOutcome outcome, string? reasonCode, string? reason, DateTimeOffset now)
    {
        var containers = Phase == PluginOperationPhase.UpdatingContainers;
        var committed = CommittedUtc is not null;
        Require(
            outcome switch
            {
                PluginOperationOutcome.Completed => committed || !containers,
                PluginOperationOutcome.LastStepFailed => committed && containers,
                PluginOperationOutcome.RolledBack or PluginOperationOutcome.RollbackFailed => !committed && containers,
                PluginOperationOutcome.Abandoned => !committed && AbandonRequestedUtc is not null,
                PluginOperationOutcome.Interrupted or PluginOperationOutcome.Failed => !committed,
                _ => false,
            },
            $"end as {outcome}");
        if (outcome == PluginOperationOutcome.Completed)
        {
            Close(PluginOperationPhase.Done, outcome, now);
            return;
        }

        RequireNamed(reasonCode, reason);
        Close(PluginOperationPhase.Failed, outcome, now);
        Explain(reasonCode!, reason!);
    }

    private static void RequireNamed(string? reasonCode, string? reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
    }

    private void Explain(string reasonCode, string reason)
    {
        ReasonCode = reasonCode;
        Reason = BoundedText.Cap(reason, ReasonLength);
    }

    private void Close(PluginOperationPhase phase, PluginOperationOutcome outcome, DateTimeOffset now)
    {
        Move(phase, now);
        Outcome = outcome;
        Candidate = null;
        FinishedUtc = now;
    }

    private void Move(PluginOperationPhase phase, DateTimeOffset now)
    {
        Phase = phase;
        ChangedUtc = now;
    }

    private void Require(bool legal, string transition)
    {
        if (FinishedUtc is not null)
        {
            throw new InvalidOperationException($"The operation {Id} of plugin '{PluginTypeId}' has ended.");
        }

        if (!legal)
        {
            throw new InvalidOperationException(
                $"The operation {Id} of plugin '{PluginTypeId}' cannot {transition} while it is {Phase}.");
        }
    }
}
