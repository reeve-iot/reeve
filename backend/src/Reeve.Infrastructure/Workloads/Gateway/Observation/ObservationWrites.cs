using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal enum ObservationWriteVerdict { Applied, AppliedWithRefusedEntry, Refused }

internal sealed class ObservationWrites(ObservationTransactions transactions, ObservationTrimmer trimmer, ILogger logger)
{
    private const string AppendOperation = "append";

    private static readonly string[] AppendFields = ["lastQ", "maxEntry", "hwQ", "hwAt", "lastId", "rev"];
    private static readonly string[] HeartbeatFields = ["hwQ", "hwAt", "paused", "rev"];

    public async Task<ObservationAppendResult> AppendAsync(Guid instanceId, Guid sessionId, IReadOnlyList<ObservationEntry> entries,
        long assignedQ, long shareBytes, string nonce, CancellationToken ct)
    {
        var snap = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
        var result = await AppendOnceAsync(snap, instanceId, sessionId, entries, assignedQ, nonce, ct).ConfigureAwait(false);
        if (result.Status != ObservationWriteStatus.Ok) return result;
        var measured = await trimmer.TrimToShareAsync(instanceId, shareBytes, ct).ConfigureAwait(false);
        return result with { MeasuredBytes = measured };
    }

    internal async Task<ObservationAppendResult> AppendOnceAsync(ObservationSnapshot snap, Guid instanceId, Guid sessionId,
        IReadOnlyList<ObservationEntry> entries, long assignedQ, string nonce, CancellationToken ct)
    {
        var s = ObservationValues.Session(sessionId);
        if (Refusal(snap, s) is { } refused)
            return new ObservationAppendResult(refused, ObservationValues.ParseSession(snap.Get("s")), 0, false, null, []);

        var lastId = ObservationTransactions.RecordedLastId(snap, instanceId, AppendOperation);
        var permission = ObservationTransactions.PermissionField(s, nonce);
        if (Missing(snap, [permission, .. AppendFields]) is { Count: > 0 } absent)
            return StopWriting(instanceId, s, AppendOperation, absent, new ObservationAppendResult(ObservationWriteStatus.Closed,
                ObservationValues.ParseSession(snap.Get("s")), 0, false, null, []));

        var stream = ObservationKeys.Stream(instanceId);
        var cur = ObservationKeys.Cur(instanceId);
        var lastQ = snap.Long("lastQ");
        var maxEntry = snap.Long("maxEntry");
        var tx = transactions.Db.CreateTransaction();
        var added = new List<(long Q, StreamId Id, Task<RedisValue> Add)>();
        var first = lastId;
        foreach (var e in entries)
        {
            if (e.Q <= lastQ) continue;
            NameValueEntry[] fields =
            [
                new("s", s), new("q", e.Q), new("k", e.Kind), new("m", e.MessageId), new("r", e.ReceivedAtMs),
                e.Drop == ObservationDrop.None ? new("f", e.Payload ?? []) : new("g", DropWire(e.Drop)),
            ];
            var id = AppendId(first, added.Count);
            added.Add((e.Q, id, tx.StreamAddAsync(stream, fields, id.ToString())));
            if (e.Drop == ObservationDrop.None) maxEntry = Math.Max(maxEntry, e.Payload?.Length ?? 0);
            lastQ = e.Q;
        }

        if (added.Count > 0) lastId = added[^1].Id;
        var set = tx.HashFieldSetAndSetExpiryAsync(cur,
        [
            new(permission, 1), new("lastQ", lastQ), new("maxEntry", maxEntry), new("hwQ", Math.Max(snap.Long("hwQ"), assignedQ)),
            new("hwAt", snap.NowMs), new("lastId", lastId.ToString()), ObservationTransactions.Rev(),
        ], (TimeSpan?)null, false, When.Exists);
        if (!await tx.ExecuteAsync().WaitAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException($"Observation append for instance {instanceId} was aborted, though nothing is watched.");

        var applied = (long)await set.ConfigureAwait(false) == 1;
        var entryRefused = await ObservationTransactions.AnyRefusedAsync(added.ConvertAll(a => a.Add)).ConfigureAwait(false);
        switch (Judge(applied, entryRefused))
        {
            case ObservationWriteVerdict.AppliedWithRefusedEntry:
                throw new ObservationStoreCorruptionException(instanceId, AppendOperation,
                    "Redis refused a stream id chosen after the last id read, so the stream holds a later entry than was read",
                    committed: true, null);
            case ObservationWriteVerdict.Refused:
                var late = await RefusedAsync(instanceId, s, AppendOperation, [permission, .. AppendFields], ct).ConfigureAwait(false);
                return new ObservationAppendResult(late.Status, late.Current, 0, false, null, []);
            default:
                return new ObservationAppendResult(ObservationWriteStatus.Ok, ObservationValues.ParseSession(s), 0,
                    !string.IsNullOrEmpty(snap.Get("pending")), lastId, added.Select(a => (a.Q, a.Id)).ToList());
        }
    }

    public async Task<ObservationHeartbeatResult> HeartbeatAsync(Guid instanceId, Guid sessionId, long assignedQ, string? paused,
        long shareBytes, bool trim, string nonce, CancellationToken ct)
    {
        var s = ObservationValues.Session(sessionId);
        long? measured = null;
        if (trim)
        {
            var first = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
            if (Refusal(first, s) is { } refused)
                return new ObservationHeartbeatResult(refused, ObservationValues.ParseSession(first.Get("s")), null, false);

            measured = await trimmer.TrimToShareAsync(instanceId, shareBytes, ct).ConfigureAwait(false);
        }

        var snap = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
        return await HeartbeatOnceAsync(snap, instanceId, sessionId, assignedQ, paused, nonce, measured, ct).ConfigureAwait(false);
    }

    internal async Task<ObservationHeartbeatResult> HeartbeatOnceAsync(ObservationSnapshot snap, Guid instanceId, Guid sessionId,
        long assignedQ, string? paused, string nonce, long? measured, CancellationToken ct)
    {
        var s = ObservationValues.Session(sessionId);
        if (Refusal(snap, s) is { } late)
            return new ObservationHeartbeatResult(late, ObservationValues.ParseSession(snap.Get("s")), null, false);

        var permission = ObservationTransactions.PermissionField(s, nonce);
        if (Missing(snap, [permission, .. HeartbeatFields]) is { Count: > 0 } absent)
            return StopWriting(instanceId, s, "heartbeat", absent, new ObservationHeartbeatResult(ObservationWriteStatus.Closed,
                ObservationValues.ParseSession(snap.Get("s")), null, false));

        var applied = (long)await transactions.Db.HashFieldSetAndSetExpiryAsync(ObservationKeys.Cur(instanceId),
        [
            new(permission, 1), new("hwQ", Math.Max(snap.Long("hwQ"), assignedQ)), new("hwAt", snap.NowMs),
            new("paused", paused ?? string.Empty), ObservationTransactions.Rev(),
        ], (TimeSpan?)null, false, When.Exists).WaitAsync(ct).ConfigureAwait(false) == 1;
        if (Judge(applied, entryRefused: false) == ObservationWriteVerdict.Applied)
            return new ObservationHeartbeatResult(ObservationWriteStatus.Ok, sessionId, measured, !string.IsNullOrEmpty(snap.Get("pending")));

        var refused = await RefusedAsync(instanceId, s, "heartbeat", [permission, .. HeartbeatFields], ct).ConfigureAwait(false);
        return new ObservationHeartbeatResult(refused.Status, refused.Current, null, false);
    }

    internal static ObservationWriteVerdict Judge(bool cursorWriteApplied, bool entryRefused) =>
        !cursorWriteApplied ? ObservationWriteVerdict.Refused
        : entryRefused ? ObservationWriteVerdict.AppliedWithRefusedEntry
        : ObservationWriteVerdict.Applied;

    internal static (ObservationWriteStatus Status, IReadOnlyList<string> Missing) Explain(ObservationSnapshot reread, string s,
        IReadOnlyList<string> listed) =>
        reread.Get("s") != s ? (ObservationWriteStatus.NotCurrent, [])
        : reread.Get("closed") == "1" ? (ObservationWriteStatus.Closed, [])
        : (ObservationWriteStatus.Closed, Missing(reread, listed));

    internal static StreamId AppendId(StreamId last, int k) => new(last.Milliseconds, last.Sequence + 1 + k);

    private async Task<(ObservationWriteStatus Status, Guid? Current)> RefusedAsync(Guid instanceId, string s, string operation,
        IReadOnlyList<string> listed, CancellationToken ct)
    {
        transactions.CountConflict();
        var reread = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
        var (status, missing) = Explain(reread, s, listed);
        if (missing.Count > 0) WarnMissing(instanceId, s, operation, missing);
        return (status, ObservationValues.ParseSession(reread.Get("s")));
    }

    private T StopWriting<T>(Guid instanceId, string s, string operation, IReadOnlyList<string> absent, T closed)
    {
        WarnMissing(instanceId, s, operation, absent);
        return closed;
    }

    private void WarnMissing(Guid instanceId, string s, string operation, IReadOnlyList<string> missing) =>
        logger.LogWarning("Observation {Operation} for session {Session} of {InstanceId} found its cursor without {Fields}; " +
                          "treating the session as closed to writes", operation, s, instanceId, string.Join(", ", missing));

    private static List<string> Missing(ObservationSnapshot snap, IEnumerable<string> listed) =>
        listed.Where(f => !snap.Fields.ContainsKey(f)).ToList();

    private static ObservationWriteStatus? Refusal(ObservationSnapshot snap, string s) =>
        snap.Get("s") != s ? ObservationWriteStatus.NotCurrent
        : snap.Get("closed") == "1" ? ObservationWriteStatus.Closed
        : null;

    private static string DropWire(ObservationDrop drop) => drop switch
    {
        ObservationDrop.None => string.Empty,
        ObservationDrop.TooLarge => "too-large",
        ObservationDrop.Overflow => "overflow",
        ObservationDrop.Paused => "paused",
        _ => throw new ArgumentOutOfRangeException(nameof(drop), drop, "Unknown observation drop reason."),
    };
}
