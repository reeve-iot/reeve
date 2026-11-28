namespace Reeve.Infrastructure.Workloads.PluginRoll;

public enum RenewResult
{
    Renewed,
    LeaseLost,
    BudgetSpent,
}

public interface IPluginRollTurns
{
    Task<PluginRollRow?> ReadAsync(string pluginTypeId, CancellationToken ct);

    Task<bool> AdoptAsync(string pluginTypeId, Guid intentId, string targetVersion, Guid? checkedOwner, CancellationToken ct);

    Task<bool> ClaimAsync(
        string pluginTypeId, Guid intentId, string targetVersion, string replicaId, Guid turnId, CancellationToken ct);

    Task<RenewResult> RenewAsync(string pluginTypeId, Guid intentId, Guid turnId, CancellationToken ct);

    Task<bool> ReleaseAsync(
        string pluginTypeId, Guid intentId, Guid turnId, string replicaId,
        TurnOutcome outcome, string reason, Guid newHaltId, CancellationToken ct);

    Task<Guid?> RecordFaultsAsync(
        string pluginTypeId, Guid intentId, Guid? readHaltId, IReadOnlyDictionary<string, RollFaultEntry> faults,
        Guid haltId, string reason, string replicaId, CancellationToken ct);

    Task<bool> RetryAsync(string pluginTypeId, Guid intentId, Guid shownHaltId, string actor, CancellationToken ct);

    Task<bool> GiveUpAsync(string pluginTypeId, Guid intentId, string actor, CancellationToken ct);
}

public sealed record PluginRollRow
{
    public required Guid IntentId { get; init; }

    public required Guid TurnId { get; init; }

    public string? ReplicaId { get; init; }

    public required string TargetVersion { get; init; }

    public string? Outcome { get; init; }

    public string? OutcomeReason { get; init; }

    public TimeSpan? Age { get; init; }

    public TimeSpan? SinceRelease { get; init; }

    public bool Released => SinceRelease is not null;

    public bool Live { get; init; }

    public bool FenceMayStand { get; init; }

    public bool GivenUp { get; init; }

    public string? GivenUpBy { get; init; }

    public DateTimeOffset? GivenUpAtUtc { get; init; }

    public DateTimeOffset? RetriedAtUtc { get; init; }

    public bool Halted { get; init; }

    public string? HaltedReplicaId { get; init; }

    public string? HaltedReason { get; init; }

    public Guid? HaltId { get; init; }

    public Guid? ShownHaltId { get; init; }

    public IReadOnlyDictionary<string, RollFaultEntry> HaltedFaults { get; init; } =
        new Dictionary<string, RollFaultEntry>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, long> Acknowledged { get; init; } =
        new Dictionary<string, long>(StringComparer.Ordinal);

    public DateTimeOffset? ExpiresAtUtc { get; init; }

    public DateTimeOffset? FenceBoundUtc { get; init; }
}
