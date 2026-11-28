namespace Reeve.Domain.Entities;

public sealed class PluginRollTurn
{
    private PluginRollTurn() { }

    public string PluginTypeId { get; private set; } = null!;
    public Guid IntentId { get; private set; }
    public Guid TurnId { get; private set; }
    public string? ReplicaId { get; private set; }
    public string TargetVersion { get; private set; } = null!;
    public DateTimeOffset? ClaimedAtUtc { get; private set; }
    public DateTimeOffset? ExpiresAtUtc { get; private set; }
    public DateTimeOffset? ReleasedAtUtc { get; private set; }
    public string? Outcome { get; private set; }
    public string? OutcomeReason { get; private set; }
    public DateTimeOffset? HaltedAtUtc { get; private set; }
    public string? HaltedReason { get; private set; }
    public string? HaltedReplicaId { get; private set; }
    public Guid? HaltId { get; private set; }
    public string? HaltedFaults { get; private set; }
    public string Acknowledged { get; private set; } = "{}";
    public int InterruptedTurns { get; private set; }
    public DateTimeOffset? RetriedAtUtc { get; private set; }
    public string? RetriedBy { get; private set; }
    public DateTimeOffset? GivenUpAtUtc { get; private set; }
    public string? GivenUpBy { get; private set; }
}
