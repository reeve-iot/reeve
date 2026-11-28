using Reeve.Infrastructure.Workloads.PluginRoll;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class InMemoryPluginRollTurns(TimeSpan lease, TimeSpan budget, TimeSpan maxHold) : IPluginRollTurns
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);

    public InMemoryPluginRollTurns()
        : this(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(120))
    {
    }

    public DateTimeOffset Now { get; set; } = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan by) => Now += by;

    public void PlantFaultWithoutSequence(string pluginTypeId, string key)
    {
        lock (_gate)
        {
            var row = _rows[Fold(pluginTypeId)];
            row.HaltedFaults ??= new Dictionary<string, Stored>(StringComparer.Ordinal);
            row.HaltedFaults[key] = new Stored(null, 1, "corrupt", "r?");
        }
    }

    public Task<PluginRollRow?> ReadAsync(string pluginTypeId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_rows.TryGetValue(Fold(pluginTypeId), out var t))
            {
                return Task.FromResult<PluginRollRow?>(null);
            }

            var now = Now;
            var expiredUnreleased = t.ReleasedAt is null && t.ExpiresAt <= now;
            return Task.FromResult<PluginRollRow?>(new PluginRollRow
            {
                IntentId = t.IntentId,
                TurnId = t.TurnId,
                ReplicaId = t.ReplicaId,
                TargetVersion = t.TargetVersion,
                Outcome = t.Outcome,
                OutcomeReason = t.OutcomeReason,
                Age = now - t.ClaimedAt,
                SinceRelease = now - t.ReleasedAt,
                Live = t.ReleasedAt is null && t.ExpiresAt > now,
                FenceMayStand = expiredUnreleased && t.ExpiresAt + maxHold > now,
                GivenUp = t.GivenUpAt is not null,
                GivenUpBy = t.GivenUpBy,
                GivenUpAtUtc = t.GivenUpAt,
                RetriedAtUtc = t.RetriedAt,
                Halted = t.HaltedAt is not null || expiredUnreleased,
                HaltedReplicaId = t.HaltedReplicaId ?? t.ReplicaId,
                HaltedReason = t.HaltedReason,
                HaltId = t.HaltId,
                ShownHaltId = t.HaltId ?? (expiredUnreleased ? t.TurnId : null),
                HaltedFaults = t.HaltedFaults?.ToDictionary(
                    f => f.Key,
                    f => new RollFaultEntry(
                        f.Value.LatestSequence ?? throw new InvalidOperationException("a fault without its sequence"),
                        f.Value.Count, f.Value.Reason, f.Value.ReplicaId),
                    StringComparer.Ordinal) ?? new Dictionary<string, RollFaultEntry>(StringComparer.Ordinal),
                Acknowledged = new Dictionary<string, long>(t.Acknowledged, StringComparer.Ordinal),
                ExpiresAtUtc = t.ExpiresAt,
                FenceBoundUtc = t.ExpiresAt + maxHold,
            });
        }
    }

    public Task<bool> AdoptAsync(string pluginTypeId, Guid intentId, string targetVersion, Guid? checkedOwner, CancellationToken ct)
    {
        lock (_gate)
        {
            var type = Fold(pluginTypeId);
            var now = Now;
            if (!_rows.TryGetValue(type, out var t))
            {
                _rows[type] = new Row
                {
                    IntentId = intentId, TurnId = Guid.NewGuid(), TargetVersion = targetVersion, ReleasedAt = now,
                };
                return Task.FromResult(true);
            }

            if (t.IntentId == checkedOwner && t.IntentId != intentId
                && (t.ReleasedAt is not null || t.ExpiresAt + maxHold <= now))
            {
                _rows[type] = new Row
                {
                    IntentId = intentId, TurnId = Guid.NewGuid(), TargetVersion = targetVersion, ReleasedAt = now,
                };
            }

            return Task.FromResult(_rows[type].IntentId == intentId);
        }
    }

    public Task<bool> ClaimAsync(
        string pluginTypeId, Guid intentId, string targetVersion, string replicaId, Guid turnId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!Owned(pluginTypeId, intentId, out var t)
                || t.TargetVersion != targetVersion
                || t.ReleasedAt is null || t.HaltedAt is not null || t.GivenUpAt is not null)
            {
                return Task.FromResult(false);
            }

            t.TurnId = turnId;
            t.ReplicaId = replicaId;
            t.ClaimedAt = Now;
            t.ExpiresAt = Now + lease;
            t.ReleasedAt = null;
            t.Outcome = null;
            t.OutcomeReason = null;
            return Task.FromResult(true);
        }
    }

    public Task<RenewResult> RenewAsync(string pluginTypeId, Guid intentId, Guid turnId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!Owned(pluginTypeId, intentId, out var t) || t.TurnId != turnId || t.ReleasedAt is not null)
            {
                return Task.FromResult(RenewResult.LeaseLost);
            }

            if (Now >= t.ClaimedAt + budget)
            {
                return Task.FromResult(RenewResult.BudgetSpent);
            }

            if (t.ExpiresAt <= Now)
            {
                return Task.FromResult(RenewResult.LeaseLost);
            }

            t.ExpiresAt = Now + lease;
            return Task.FromResult(RenewResult.Renewed);
        }
    }

    public Task<bool> ReleaseAsync(
        string pluginTypeId, Guid intentId, Guid turnId, string replicaId,
        TurnOutcome outcome, string reason, Guid newHaltId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!Owned(pluginTypeId, intentId, out var t) || t.TurnId != turnId || t.ReleasedAt is not null)
            {
                return Task.FromResult(false);
            }

            var now = Now;
            var wire = TurnOutcomeFunction.Wire(outcome);
            var late = t.ExpiresAt <= now;
            var secondInterrupted = outcome == TurnOutcome.Interrupted && t.InterruptedTurns >= 1;
            var halts = outcome == TurnOutcome.Failed || late || secondInterrupted;

            t.ReleasedAt = now;
            t.Outcome = wire;
            t.OutcomeReason = reason;
            t.InterruptedTurns += outcome == TurnOutcome.Interrupted ? 1 : 0;
            if (halts)
            {
                t.HaltId = newHaltId;
                t.HaltedAt ??= now;
                t.HaltedReason ??= outcome == TurnOutcome.Failed ? reason
                    : late ? $"did not finish in its lease (then: {wire})"
                    : "two turns ended with their replica stopping";
                t.HaltedReplicaId ??= replicaId;
            }

            return Task.FromResult(true);
        }
    }

    public Task<Guid?> RecordFaultsAsync(
        string pluginTypeId, Guid intentId, Guid? readHaltId, IReadOnlyDictionary<string, RollFaultEntry> faults,
        Guid haltId, string reason, string replicaId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!Owned(pluginTypeId, intentId, out var t) || t.GivenUpAt is not null || t.HaltId != readHaltId)
            {
                return Task.FromResult<Guid?>(null);
            }

            var merged = new Dictionary<string, Stored>(
                t.HaltedFaults ?? new Dictionary<string, Stored>(), StringComparer.Ordinal);
            foreach (var (key, entry) in faults)
            {
                if (!merged.TryGetValue(key, out var kept) || kept.LatestSequence is null || entry.LatestSequence > kept.LatestSequence)
                {
                    merged[key] = new Stored(entry.LatestSequence, entry.Count, entry.Reason, entry.ReplicaId);
                }
            }

            var didNotFinish = t.ReleasedAt is null && t.ExpiresAt <= Now;
            t.HaltedFaults = merged;
            t.HaltId = haltId;
            t.HaltedAt ??= Now;
            t.HaltedReason ??= didNotFinish ? "did not finish its turn" : reason;
            t.HaltedReplicaId ??= didNotFinish ? t.ReplicaId : replicaId;
            return Task.FromResult<Guid?>(t.HaltId);
        }
    }

    public Task<bool> RetryAsync(string pluginTypeId, Guid intentId, Guid shownHaltId, string actor, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!Owned(pluginTypeId, intentId, out var t) || t.GivenUpAt is not null
                || !(t.ReleasedAt is not null || t.ExpiresAt + maxHold <= Now)
                || !(t.HaltId == shownHaltId || (t.HaltId is null && t.ReleasedAt is null && t.TurnId == shownHaltId)))
            {
                return Task.FromResult(false);
            }

            foreach (var (key, fault) in t.HaltedFaults ?? [])
            {
                if (fault.LatestSequence is { } sequence)
                {
                    t.Acknowledged[key] = t.Acknowledged.TryGetValue(key, out var seen) ? Math.Max(seen, sequence) : sequence;
                }
            }

            t.HaltId = null;
            t.HaltedFaults = null;
            t.HaltedAt = null;
            t.HaltedReason = null;
            t.HaltedReplicaId = null;
            t.ReleasedAt ??= Now;
            t.Outcome = "retried";
            t.RetriedAt = Now;
            t.RetriedBy = actor;
            t.InterruptedTurns = 0;
            return Task.FromResult(true);
        }
    }

    public Task<bool> GiveUpAsync(string pluginTypeId, Guid intentId, string actor, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!Owned(pluginTypeId, intentId, out var t) || t.GivenUpAt is not null
                || !(t.ReleasedAt is not null || t.ExpiresAt + maxHold <= Now))
            {
                return Task.FromResult(false);
            }

            var unreleased = t.ReleasedAt is null;
            t.GivenUpAt = Now;
            t.GivenUpBy = actor;
            t.ReleasedAt ??= Now;
            t.Outcome ??= "unfinished";
            if (unreleased)
            {
                t.HaltedAt ??= Now;
                t.HaltedReason ??= "did not finish its turn";
                t.HaltedReplicaId ??= t.ReplicaId;
            }

            return Task.FromResult(true);
        }
    }

    private static string Fold(string pluginTypeId) => pluginTypeId.Trim().ToLowerInvariant();

    private bool Owned(string pluginTypeId, Guid intentId, out Row row) =>
        _rows.TryGetValue(Fold(pluginTypeId), out row!) && row.IntentId == intentId;

    private sealed record Stored(long? LatestSequence, int Count, string Reason, string ReplicaId);

    private sealed class Row
    {
        public Guid IntentId { get; set; }
        public Guid TurnId { get; set; }
        public string? ReplicaId { get; set; }
        public string TargetVersion { get; set; } = "";
        public DateTimeOffset? ClaimedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public DateTimeOffset? ReleasedAt { get; set; }
        public string? Outcome { get; set; }
        public string? OutcomeReason { get; set; }
        public DateTimeOffset? HaltedAt { get; set; }
        public string? HaltedReason { get; set; }
        public string? HaltedReplicaId { get; set; }
        public Guid? HaltId { get; set; }
        public Dictionary<string, Stored>? HaltedFaults { get; set; }
        public Dictionary<string, long> Acknowledged { get; } = new(StringComparer.Ordinal);
        public int InterruptedTurns { get; set; }
        public DateTimeOffset? RetriedAt { get; set; }
        public string? RetriedBy { get; set; }
        public DateTimeOffset? GivenUpAt { get; set; }
        public string? GivenUpBy { get; set; }
    }
}
