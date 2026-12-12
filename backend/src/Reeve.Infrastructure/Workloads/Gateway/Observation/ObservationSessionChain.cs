using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationSessionChain(ObservationTransactions transactions, ILogger logger)
{
    private const string CloseOperation = "close";
    private const string PendingField = "pending";
    private const string LastIdField = "lastId";
    private const string TaintedField = "tainted";
    private const string ClosedField = "closed";
    private const string ClosedLastField = "closedLast";
    private const string PendingGenField = "pendingGen";
    private const string NextGenField = "nextGen";

    private const long MemoLifetimeMs = 10 * 60 * 1000;

    public Task<ObservationOpenResult> OpenAsync(Guid instanceId, Guid sessionId, long? generation, string opt, bool force,
        string? nonce, CancellationToken ct)
    {
        nonce ??= ObservationTransactions.NewNonce();
        return transactions.RetryAsync(instanceId, "open", async () =>
        {
            var snap = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
            return await OpenOnceAsync(snap, instanceId, ObservationValues.Session(sessionId), generation, opt, force, nonce, ct)
                .ConfigureAwait(false);
        }, ct);
    }

    internal async Task<(bool, ObservationOpenResult)> OpenOnceAsync(ObservationSnapshot snap, Guid instanceId, string s,
        long? generation, string opt, bool force, string nonce, CancellationToken ct)
    {
        var cur = ObservationKeys.Cur(instanceId);
        var cs = snap.Get("s");
        if (cs == s)
        {
            return StreamId.TryParse(snap.Get("openId"), out var existing)
                ? (true, new ObservationOpenResult(ObservationOpenStatus.Opened, existing, snap.Long("gen"),
                    await PriorClosedAsync(instanceId, existing, ct).ConfigureAwait(false), snap.Nonce(s)))
                : throw new ObservationStoreCorruptionException(instanceId, "open", "cur names the session but has no openId",
                    committed: false, null);
        }

        var memoField = "g:" + s;
        var memo = snap.Get(memoField);
        var nextGen = snap.Long(NextGenField);
        var gen = generation ?? (ObservationValues.TryLong(memo, out var memoised) ? memoised : Math.Max(nextGen + 1, snap.NowMs));
        var writeMemo = memo is null;
        nextGen = Math.Max(nextGen, gen);

        if (gen < snap.Long("gen") || gen < snap.Long(PendingGenField))
            return await SupersededAsync(snap, cur, memoField, gen, writeMemo, ct).ConfigureAwait(false);

        var closed = snap.Get(ClosedField) == "1";
        var replicating = snap.Get("opt") != ObservationOptIn.OffOpt;
        if (cs is not null && !closed && !force && replicating)
            return await WaitAsync(snap, cur, s, gen, nextGen, writeMemo, ct).ConfigureAwait(false);

        var (prior, priorLastQ, priorClosed) = PriorOf(snap, cs, closed);

        var stream = ObservationKeys.Stream(instanceId);
        var tx = transactions.Guarded(snap, cur);
        if (!StreamId.TryParse(snap.Get(LastIdField), out var lastId))
        {
            (lastId, var length) = await transactions.ReadStreamEndAsync(stream, ct).ConfigureAwait(false);
            tx.AddCondition(Condition.StreamLengthEqual(stream, length));
        }

        var openId = lastId.NextMs(snap.NowMs);
        var reset = new List<HashEntry>
        {
            new("s", s), new("gen", gen), new(NextGenField, nextGen), new("openId", openId.ToString()), new(LastIdField, openId.ToString()),
            new("lastQ", 0), new("hwQ", 0), new("hwAt", snap.NowMs), new(ClosedField, 0), new(ClosedLastField, string.Empty),
            new("closedAt", string.Empty), new(TaintedField, string.Empty), new(PendingField, string.Empty),
            new(PendingGenField, string.Empty), new("paused", string.Empty), new("maxEntry", 0), new("opt", opt),
            new(ObservationTransactions.PermissionField(s, nonce), 1), ObservationTransactions.Rev(),
        };
        var memos = snap.Fields.Where(f => f.Key.StartsWith("g:", StringComparison.Ordinal))
            .Select(f => (f.Key, Value: ObservationValues.Num(f.Value)))
            .Concat(writeMemo ? new[] { (Key: memoField, Value: gen) } : [])
            .Where(m => m.Value >= snap.NowMs - MemoLifetimeMs);
        reset.AddRange(memos.Select(m => new HashEntry(m.Key, m.Value)));

        var added = tx.StreamAddAsync(stream,
        [
            new("g", "open"), new("s", s), new("prior", prior), new("priorLastQ", priorLastQ),
            new("priorClosed", priorClosed), new("opt", opt),
        ], openId.ToString());
        _ = tx.KeyDeleteAsync(cur);
        _ = tx.HashSetAsync(cur, reset.ToArray());
        if (!await transactions.CommitAsync(tx, ct).ConfigureAwait(false)) return (false, default);

        await ObservationTransactions.ThrowIfRejectedAsync(instanceId, "open", [added]).ConfigureAwait(false);
        return (true, new ObservationOpenResult(ObservationOpenStatus.Opened, openId, gen, priorClosed == "1", nonce));
    }

    private async Task<(bool, ObservationOpenResult)> SupersededAsync(
        ObservationSnapshot snap, RedisKey cur, string memoField, long gen, bool writeMemo, CancellationToken ct)
    {
        if (!writeMemo) return (true, new ObservationOpenResult(ObservationOpenStatus.Superseded, StreamId.Zero, gen, false));
        var memoTx = transactions.Guarded(snap, cur);
        _ = memoTx.HashSetAsync(cur, [new(memoField, gen), ObservationTransactions.Rev()]);
        return await transactions.CommitAsync(memoTx, ct).ConfigureAwait(false)
            ? (true, new ObservationOpenResult(ObservationOpenStatus.Superseded, StreamId.Zero, gen, false))
            : (false, default);
    }

    private static (string Prior, string PriorLastQ, string PriorClosed) PriorOf(ObservationSnapshot snap, string? cs, bool closed)
    {
        string prior = string.Empty, priorLastQ = "0", priorClosed = "1";
        if (cs is not null)
        {
            prior = cs;
            priorLastQ = snap.Get("lastQ") ?? "0";
            var cleanClose = closed && ObservationValues.TryLong(snap.Get(ClosedLastField), out var closedLast)
                             && closedLast <= ObservationValues.Num(priorLastQ) && string.IsNullOrEmpty(snap.Get(TaintedField));
            if (!cleanClose) priorClosed = "0";
        }

        return (prior, priorLastQ, priorClosed);
    }

    private async Task<bool> PriorClosedAsync(Guid instanceId, StreamId openId, CancellationToken ct)
    {
        var id = openId.ToString();
        var entries = await transactions.Db.StreamRangeAsync(ObservationKeys.Stream(instanceId), id, id, 1).WaitAsync(ct)
            .ConfigureAwait(false);
        return entries.Length == 1 && (string?)entries[0]["priorClosed"] == "1";
    }

    private async Task<(bool, ObservationOpenResult)> WaitAsync(ObservationSnapshot snap, RedisKey cur, string s, long gen,
        long nextGen, bool writeMemo, CancellationToken ct)
    {
        var waiting = new ObservationOpenResult(ObservationOpenStatus.Wait, StreamId.Zero, gen, false);
        if (!writeMemo && snap.Get(PendingField) == s && snap.Long(PendingGenField) == gen && snap.Long(NextGenField) == nextGen)
            return (true, waiting);

        var tx = transactions.Guarded(snap, cur);
        var fields = new List<HashEntry>
        {
            new(PendingField, s), new(PendingGenField, gen), new(NextGenField, nextGen), ObservationTransactions.Rev(),
        };
        if (writeMemo) fields.Add(new("g:" + s, gen));
        _ = tx.HashSetAsync(cur, fields.ToArray());
        return await transactions.CommitAsync(tx, ct).ConfigureAwait(false) ? (true, waiting) : (false, default);
    }

    public Task<long> ReserveGenerationAsync(Guid instanceId, Guid sessionId, CancellationToken ct) =>
        transactions.RetryAsync(instanceId, "reserve", async () =>
        {
            var s = ObservationValues.Session(sessionId);
            var snap = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
            if (ObservationValues.TryLong(snap.Get("g:" + s), out var memoised)) return (true, memoised);
            if (snap.Get("s") == s) return (true, snap.Long("gen"));

            var gen = Math.Max(snap.Long(NextGenField) + 1, snap.NowMs);
            var cur = ObservationKeys.Cur(instanceId);
            var tx = transactions.Guarded(snap, cur);
            _ = tx.HashSetAsync(cur, [new("g:" + s, gen), new(NextGenField, gen), ObservationTransactions.Rev()]);
            return (await transactions.CommitAsync(tx, ct).ConfigureAwait(false), gen);
        }, ct);

    public Task<bool> WithdrawPendingAsync(Guid instanceId, Guid sessionId, CancellationToken ct) =>
        transactions.RetryAsync(instanceId, "withdraw", async () =>
        {
            var snap = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
            if (snap.Get(PendingField) != ObservationValues.Session(sessionId)) return (true, false);
            var cur = ObservationKeys.Cur(instanceId);
            var tx = transactions.Guarded(snap, cur);
            _ = tx.HashSetAsync(cur, [new(PendingField, string.Empty), new(PendingGenField, string.Empty), ObservationTransactions.Rev()]);
            return (await transactions.CommitAsync(tx, ct).ConfigureAwait(false), true);
        }, ct);

    public Task<ObservationWriteStatus> CloseAsync(Guid instanceId, Guid sessionId, long lastAssignedQ, CancellationToken ct) =>
        transactions.RetryAsync(instanceId, CloseOperation, async () =>
        {
            var s = ObservationValues.Session(sessionId);
            var snap = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
            if (snap.Get("s") != s) return (true, ObservationWriteStatus.NotCurrent);
            var alreadyClosed = snap.Get(ClosedField) == "1";
            var closedLast = snap.Long(ClosedLastField);
            var markerStands = snap.Get("closeId") is not { } closeId || closeId == snap.Get(LastIdField);
            if (alreadyClosed && lastAssignedQ <= closedLast && markerStands) return (true, ObservationWriteStatus.Ok);

            var id = ObservationTransactions.RecordedLastId(snap, instanceId, CloseOperation).NextMs(snap.NowMs).ToString();
            var cur = ObservationKeys.Cur(instanceId);
            var tx = transactions.Guarded(snap, cur);
            var added = tx.StreamAddAsync(ObservationKeys.Stream(instanceId),
                [new("g", CloseOperation), new("s", s), new("last", Math.Max(lastAssignedQ, closedLast))], id);
            var fields = new List<HashEntry>
            {
                new(ClosedLastField, Math.Max(lastAssignedQ, closedLast)), new(LastIdField, id), new("closeId", id),
                ObservationTransactions.Rev(),
            };
            if (!alreadyClosed) fields.AddRange([new(ClosedField, 1), new("closedAt", snap.NowMs)]);
            _ = tx.HashSetAsync(cur, fields.ToArray());
            var permissions = snap.PermissionFields.Select(f => (RedisValue)f).ToArray();
            if (permissions.Length > 0) _ = tx.HashDeleteAsync(cur, permissions);
            if (!await transactions.CommitAsync(tx, ct).ConfigureAwait(false)) return (false, ObservationWriteStatus.Ok);
            await ObservationTransactions.ThrowIfRejectedAsync(instanceId, CloseOperation, [added]).ConfigureAwait(false);
            return (true, ObservationWriteStatus.Ok);
        }, ct);

    public Task<ObservationWriteStatus> RearmAsync(Guid instanceId, Guid sessionId, string current, string next,
        CancellationToken ct) =>
        transactions.RetryAsync(instanceId, "rearm", async () =>
        {
            var snap = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
            return await RearmOnceAsync(snap, instanceId, sessionId, current, next, ct).ConfigureAwait(false);
        }, ct);

    internal async Task<(bool Committed, ObservationWriteStatus Status)> RearmOnceAsync(ObservationSnapshot snap, Guid instanceId,
        Guid sessionId, string current, string next, CancellationToken ct)
    {
        var s = ObservationValues.Session(sessionId);
        if (snap.Get("s") != s) return (true, ObservationWriteStatus.NotCurrent);
        if (snap.Get(ClosedField) == "1") return (true, ObservationWriteStatus.Closed);
        var from = ObservationTransactions.PermissionField(s, current);
        var to = ObservationTransactions.PermissionField(s, next);
        if (snap.Fields.ContainsKey(to)) return (true, ObservationWriteStatus.Ok);
        if (!snap.Fields.ContainsKey(from))
        {
            logger.LogWarning("Observation rearm for session {Session} of {InstanceId} found its cursor without {Field}; " +
                              "treating the session as closed to writes", s, instanceId, from);
            return (true, ObservationWriteStatus.Closed);
        }

        var moved = ObservationTransactions.RecordedLastId(snap, instanceId, "rearm").NextMs(snap.NowMs);
        var stream = ObservationKeys.Stream(instanceId);
        var (streamLast, length) = await transactions.ReadStreamEndAsync(stream, ct).ConfigureAwait(false);
        if (streamLast == StreamId.Zero)
            throw new ObservationStoreCorruptionException(instanceId, "rearm", "cur is open but its stream is missing",
                committed: false, null);
        var cur = ObservationKeys.Cur(instanceId);
        var tx = transactions.Guarded(snap, cur);
        tx.AddCondition(Condition.StreamLengthEqual(stream, length));
        var fence = streamLast < moved
            ? tx.ExecuteAsync("XSETID", stream, moved.ToString())
            : Task.FromResult(RedisResult.Create(RedisValue.Null));
        _ = tx.HashDeleteAsync(cur, from);
        _ = tx.HashSetAsync(cur, [new(to, 1), new(LastIdField, moved.ToString()), ObservationTransactions.Rev()]);
        if (!await transactions.CommitAsync(tx, ct).ConfigureAwait(false)) return (false, default);

        await fence.ConfigureAwait(false);
        return (true, ObservationWriteStatus.Ok);
    }

    public Task<bool> TaintAsync(Guid instanceId, Guid? sessionId, CancellationToken ct) =>
        transactions.RetryAsync(instanceId, "taint", async () =>
        {
            var marker = sessionId is { } id ? ObservationValues.Session(id) : "*";
            var snap = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
            var cs = snap.Get("s");
            if (cs is null || (marker != "*" && cs == marker)) return (true, false);
            if (snap.Get(TaintedField) == marker) return (true, false);
            var cur = ObservationKeys.Cur(instanceId);
            var tx = transactions.Guarded(snap, cur);
            _ = tx.HashSetAsync(cur, [new(TaintedField, marker), ObservationTransactions.Rev()]);
            return (await transactions.CommitAsync(tx, ct).ConfigureAwait(false), true);
        }, ct);
}
