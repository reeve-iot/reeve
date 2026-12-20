using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public sealed class PostgresPluginRollTurns(
    IServiceScopeFactory scopeFactory,
    IOptions<PluginRollOptions> roll,
    IOptions<WorkloadGatewayOptions> gateway) : IPluginRollTurns
{
    private const string AdoptSql = """
        INSERT INTO integration.plugin_roll_turns AS t (plugin_type_id, intent_id, turn_id, target_version, released_at_utc)
        VALUES (@type, @intent, @fresh_turn, @target, now())
        ON CONFLICT (plugin_type_id) DO UPDATE
           SET intent_id = excluded.intent_id, turn_id = excluded.turn_id, target_version = excluded.target_version,
               replica_id = NULL, claimed_at_utc = NULL, expires_at_utc = NULL, released_at_utc = now(), outcome = NULL,
               outcome_reason = NULL, halted_at_utc = NULL, halted_reason = NULL, halted_replica_id = NULL,
               halt_id = NULL, halted_faults = NULL, acknowledged = jsonb_build_object(),
               retried_at_utc = NULL, retried_by = NULL, given_up_at_utc = NULL, given_up_by = NULL, interrupted_turns = 0
         WHERE t.intent_id = @checked_owner AND t.intent_id <> excluded.intent_id
           AND (t.released_at_utc IS NOT NULL OR t.expires_at_utc + @max_hold <= now())
        RETURNING intent_id AS "Value"
        """;

    private const string RecordFaultsSql = """
        UPDATE integration.plugin_roll_turns AS t
           SET halted_faults = (SELECT jsonb_object_agg(k, v)
                                  FROM (SELECT DISTINCT ON (k) k, v
                                          FROM (SELECT e.key AS k, e.value AS v
                                                  FROM jsonb_each(COALESCE(t.halted_faults, jsonb_build_object())) AS e
                                                UNION ALL
                                                SELECT n.key, n.value FROM jsonb_each(@faults) AS n) AS lists
                                         ORDER BY k, (v ->> 'latestSequence')::bigint DESC NULLS LAST) AS kept),
               halt_id = @halt,
               halted_at_utc     = COALESCE(halted_at_utc, now()),
               halted_reason     = COALESCE(halted_reason,
                                     CASE WHEN released_at_utc IS NULL AND expires_at_utc <= now()
                                          THEN 'did not finish its turn' ELSE @reason END),
               halted_replica_id = COALESCE(halted_replica_id,
                                     CASE WHEN released_at_utc IS NULL AND expires_at_utc <= now()
                                          THEN replica_id ELSE @replica END)
         WHERE plugin_type_id = @type AND intent_id = @intent AND given_up_at_utc IS NULL
           AND halt_id IS NOT DISTINCT FROM @read_halt
        RETURNING halt_id AS "Value"
        """;

    private const string RetrySql = """
        UPDATE integration.plugin_roll_turns AS t
           SET acknowledged = (SELECT COALESCE(jsonb_object_agg(k, s), jsonb_build_object())
                                 FROM (SELECT k, max(s) AS s
                                         FROM (SELECT a.key AS k, a.value::bigint AS s
                                                 FROM jsonb_each_text(t.acknowledged) AS a
                                               UNION ALL
                                               SELECT f.key, (f.value ->> 'latestSequence')::bigint
                                                 FROM jsonb_each(COALESCE(t.halted_faults, jsonb_build_object())) AS f
                                                WHERE f.value ->> 'latestSequence' IS NOT NULL) AS acked
                                        GROUP BY k) AS merged),
               halt_id = NULL, halted_faults = NULL,
               halted_at_utc = NULL, halted_reason = NULL, halted_replica_id = NULL,
               released_at_utc = COALESCE(released_at_utc, now()), outcome = 'retried',
               retried_at_utc = now(), retried_by = @actor, interrupted_turns = 0
         WHERE plugin_type_id = @type AND intent_id = @intent AND given_up_at_utc IS NULL
           AND (released_at_utc IS NOT NULL OR expires_at_utc + @max_hold <= now())
           AND (halt_id = @shown OR (halt_id IS NULL AND released_at_utc IS NULL AND turn_id = @shown))
        RETURNING turn_id AS "Value"
        """;


    private TimeSpan Lease => roll.Value.TurnLease;

    private TimeSpan TurnBudget => roll.Value.TurnBudget;

    private TimeSpan MaxHold => gateway.Value.InstallFenceMaxHold;

    public async Task<PluginRollRow?> ReadAsync(string pluginTypeId, CancellationToken ct)
    {
        var maxHold = MaxHold;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var read = await db.PluginRollTurns.AsNoTracking()
            .Where(t => t.PluginTypeId == pluginTypeId)
            .Select(t => new Shape(
                t.IntentId, t.ReplicaId, t.TurnId, t.TargetVersion, t.Outcome, t.OutcomeReason,
                DateTimeOffset.UtcNow - t.ClaimedAtUtc,
                DateTimeOffset.UtcNow - t.ReleasedAtUtc,
                t.ReleasedAtUtc == null && t.ExpiresAtUtc > DateTimeOffset.UtcNow,
                t.ReleasedAtUtc == null && t.ExpiresAtUtc <= DateTimeOffset.UtcNow
                    && t.ExpiresAtUtc + maxHold > DateTimeOffset.UtcNow,
                t.GivenUpAtUtc != null, t.GivenUpBy, t.GivenUpAtUtc, t.RetriedAtUtc,
                t.HaltedAtUtc != null || (t.ReleasedAtUtc == null && t.ExpiresAtUtc <= DateTimeOffset.UtcNow),
                t.HaltedReplicaId ?? t.ReplicaId, t.HaltedReason, t.HaltId,
                t.HaltId ?? (t.ReleasedAtUtc == null && t.ExpiresAtUtc <= DateTimeOffset.UtcNow ? t.TurnId : null),
                t.HaltedFaults, t.Acknowledged, t.ExpiresAtUtc, t.ExpiresAtUtc + maxHold))
            .ToListAsync(ct);
        return read.Count == 0 ? null : Map(read[0]);
    }

    public async Task<bool> AdoptAsync(
        string pluginTypeId, Guid intentId, string targetVersion, Guid? checkedOwner, CancellationToken ct)
    {
        var written = await QueryAsync<Guid>(
            AdoptSql, ct, Text("type", pluginTypeId), Uuid("intent", intentId), Uuid("fresh_turn", Guid.NewGuid()),
            Text("target", targetVersion), Uuid("checked_owner", checkedOwner), Interval("max_hold", MaxHold));
        if (written.Count > 0)
        {
            return true;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var owners = await db.PluginRollTurns.AsNoTracking()
            .Where(t => t.PluginTypeId == pluginTypeId).Select(t => t.IntentId).ToListAsync(ct);
        return owners.Count > 0 && owners[0] == intentId;
    }

    public async Task<bool> ClaimAsync(
        string pluginTypeId, Guid intentId, string targetVersion, string replicaId, Guid turnId, CancellationToken ct)
    {
        var lease = Lease;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginRollTurns
            .Where(t => t.PluginTypeId == pluginTypeId && t.IntentId == intentId && t.TargetVersion == targetVersion
                && t.ReleasedAtUtc != null && t.HaltedAtUtc == null && t.GivenUpAtUtc == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(t => t.TurnId, turnId)
                .SetProperty(t => t.ReplicaId, replicaId)
                .SetProperty(t => t.ClaimedAtUtc, t => DateTimeOffset.UtcNow)
                .SetProperty(t => t.ExpiresAtUtc, t => DateTimeOffset.UtcNow + lease)
                .SetProperty(t => t.ReleasedAtUtc, (DateTimeOffset?)null)
                .SetProperty(t => t.Outcome, (string?)null)
                .SetProperty(t => t.OutcomeReason, (string?)null), ct) > 0;
    }

    public async Task<RenewResult> RenewAsync(string pluginTypeId, Guid intentId, Guid turnId, CancellationToken ct)
    {
        var (lease, budget) = (Lease, TurnBudget);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        if (await db.PluginRollTurns
                .Where(t => t.PluginTypeId == pluginTypeId && t.IntentId == intentId && t.TurnId == turnId && t.ReleasedAtUtc == null
                    && t.ExpiresAtUtc > DateTimeOffset.UtcNow && DateTimeOffset.UtcNow < t.ClaimedAtUtc + budget)
                .ExecuteUpdateAsync(set => set.SetProperty(t => t.ExpiresAtUtc, t => DateTimeOffset.UtcNow + lease), ct) > 0)
        {
            return RenewResult.Renewed;
        }

        try
        {
            var spent = await db.PluginRollTurns.AsNoTracking()
                .Where(t => t.PluginTypeId == pluginTypeId)
                .Select(t => t.IntentId == intentId && t.TurnId == turnId && t.ReleasedAtUtc == null
                    && DateTimeOffset.UtcNow >= t.ClaimedAtUtc + budget)
                .ToListAsync(ct);
            return spent.Count > 0 && spent[0] ? RenewResult.BudgetSpent : RenewResult.LeaseLost;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return RenewResult.LeaseLost;
        }
    }

    public async Task<bool> ReleaseAsync(
        string pluginTypeId, Guid intentId, Guid turnId, string replicaId,
        TurnOutcome outcome, string reason, Guid newHaltId, CancellationToken ct)
    {
        var wire = TurnOutcomeFunction.Wire(outcome);
        var failed = wire == "failed";
        var interrupted = wire == "interrupted";
        var interruptions = interrupted ? 1 : 0;
        var lateReason = "did not finish in its lease (then: " + wire + ")";
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginRollTurns
            .Where(t => t.PluginTypeId == pluginTypeId && t.IntentId == intentId && t.TurnId == turnId && t.ReleasedAtUtc == null)
            .ExecuteUpdateAsync(set =>
            {
                ApplyReleaseOutcome(set, wire, reason, interruptions);
                ApplyReleaseHalt(set, failed, interrupted, newHaltId);
                ApplyReleaseHaltDetails(set, failed, interrupted, reason, lateReason, replicaId);
            }, ct) == 1;
    }

    private static void ApplyReleaseOutcome(
        UpdateSettersBuilder<PluginRollTurn> set, string wire, string reason, int interruptions) => set
            .SetProperty(t => t.ReleasedAtUtc, t => DateTimeOffset.UtcNow)
            .SetProperty(t => t.Outcome, wire)
            .SetProperty(t => t.OutcomeReason, reason)
            .SetProperty(t => t.InterruptedTurns, t => t.InterruptedTurns + interruptions);

    private static void ApplyReleaseHalt(
        UpdateSettersBuilder<PluginRollTurn> set, bool failed, bool interrupted, Guid newHaltId) => set
            .SetProperty(t => t.HaltId, t =>
                failed || t.ExpiresAtUtc <= DateTimeOffset.UtcNow || (interrupted && t.InterruptedTurns >= 1) ? newHaltId : t.HaltId)
            .SetProperty(t => t.HaltedAtUtc, t => t.HaltedAtUtc ?? (
                failed || t.ExpiresAtUtc <= DateTimeOffset.UtcNow || (interrupted && t.InterruptedTurns >= 1)
                    ? DateTimeOffset.UtcNow : null));

    private static void ApplyReleaseHaltDetails(
        UpdateSettersBuilder<PluginRollTurn> set, bool failed, bool interrupted, string reason, string lateReason, string replicaId) => set
            .SetProperty(t => t.HaltedReason, t => t.HaltedReason ?? (
                failed ? reason
                : t.ExpiresAtUtc <= DateTimeOffset.UtcNow ? lateReason
                : interrupted && t.InterruptedTurns >= 1 ? "two turns ended with their replica stopping" : null))
            .SetProperty(t => t.HaltedReplicaId, t => t.HaltedReplicaId ?? (
                failed || t.ExpiresAtUtc <= DateTimeOffset.UtcNow || (interrupted && t.InterruptedTurns >= 1)
                    ? replicaId : null));

    public async Task<Guid?> RecordFaultsAsync(
        string pluginTypeId, Guid intentId, Guid? readHaltId, IReadOnlyDictionary<string, RollFaultEntry> faults,
        Guid haltId, string reason, string replicaId, CancellationToken ct)
    {
        var written = await QueryAsync<Guid>(
            RecordFaultsSql, ct, Text("type", pluginTypeId), Uuid("intent", intentId), Uuid("read_halt", readHaltId),
            new NpgsqlParameter("faults", NpgsqlDbType.Jsonb) { Value = RollFaults.EncodeFaults(faults) },
            Uuid("halt", haltId), Text("reason", reason), Text("replica", replicaId));
        return written.Count > 0 ? written[0] : null;
    }

    public async Task<bool> RetryAsync(string pluginTypeId, Guid intentId, Guid shownHaltId, string actor, CancellationToken ct) =>
        (await QueryAsync<Guid>(
            RetrySql, ct, Text("type", pluginTypeId), Uuid("intent", intentId), Uuid("shown", shownHaltId),
            Text("actor", actor), Interval("max_hold", MaxHold))).Count > 0;

    public async Task<bool> GiveUpAsync(string pluginTypeId, Guid intentId, string actor, CancellationToken ct)
    {
        var maxHold = MaxHold;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginRollTurns
            .Where(t => t.PluginTypeId == pluginTypeId && t.IntentId == intentId && t.GivenUpAtUtc == null
                && (t.ReleasedAtUtc != null || t.ExpiresAtUtc + maxHold <= DateTimeOffset.UtcNow))
            .ExecuteUpdateAsync(set => set
                .SetProperty(t => t.GivenUpAtUtc, t => DateTimeOffset.UtcNow)
                .SetProperty(t => t.GivenUpBy, actor)
                .SetProperty(t => t.ReleasedAtUtc, t => t.ReleasedAtUtc ?? DateTimeOffset.UtcNow)
                .SetProperty(t => t.Outcome, t => t.Outcome ?? "unfinished")
                .SetProperty(t => t.HaltedAtUtc, t => t.HaltedAtUtc ?? (t.ReleasedAtUtc == null ? DateTimeOffset.UtcNow : null))
                .SetProperty(t => t.HaltedReason, t => t.HaltedReason ?? (t.ReleasedAtUtc == null ? "did not finish its turn" : null))
                .SetProperty(t => t.HaltedReplicaId, t => t.HaltedReplicaId ?? (t.ReleasedAtUtc == null ? t.ReplicaId : null)), ct) > 0;
    }

    private static PluginRollRow Map(Shape r) => new()
    {
        IntentId = r.IntentId,
        ReplicaId = r.ReplicaId,
        TurnId = r.TurnId,
        TargetVersion = r.TargetVersion,
        Outcome = r.Outcome,
        OutcomeReason = r.OutcomeReason,
        Age = r.Age,
        SinceRelease = r.SinceRelease,
        Live = r.Live,
        FenceMayStand = r.FenceMayStand,
        GivenUp = r.GivenUp,
        GivenUpBy = r.GivenUpBy,
        GivenUpAtUtc = r.GivenUpAtUtc,
        RetriedAtUtc = r.RetriedAtUtc,
        Halted = r.Halted,
        HaltedReplicaId = r.HaltedReplicaId,
        HaltedReason = r.HaltedReason,
        HaltId = r.HaltId,
        ShownHaltId = r.ShownHaltId,
        HaltedFaults = RollFaults.DecodeFaults(r.HaltedFaults),
        Acknowledged = RollFaults.DecodeAcknowledged(r.Acknowledged),
        ExpiresAtUtc = r.ExpiresAtUtc,
        FenceBoundUtc = r.FenceBoundUtc,
    };


    private static NpgsqlParameter Text(string name, string value) =>
        new(name, NpgsqlDbType.Text) { Value = value };

    private static NpgsqlParameter Uuid(string name, Guid? value) =>
        new(name, NpgsqlDbType.Uuid) { Value = value is { } id ? id : DBNull.Value };

    private static NpgsqlParameter Interval(string name, TimeSpan value) =>
        new(name, NpgsqlDbType.Interval) { Value = value };

    private async Task<List<T>> QueryAsync<T>(string sql, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.Database.SqlQueryRaw<T>(sql, parameters).ToListAsync(ct);
    }

    private sealed record Shape(
        Guid IntentId, string? ReplicaId, Guid TurnId, string TargetVersion, string? Outcome, string? OutcomeReason,
        TimeSpan? Age, TimeSpan? SinceRelease, bool Live, bool FenceMayStand, bool GivenUp, string? GivenUpBy,
        DateTimeOffset? GivenUpAtUtc, DateTimeOffset? RetriedAtUtc, bool Halted, string? HaltedReplicaId, string? HaltedReason,
        Guid? HaltId, Guid? ShownHaltId, string? HaltedFaults, string Acknowledged, DateTimeOffset? ExpiresAtUtc,
        DateTimeOffset? FenceBoundUtc);
}
