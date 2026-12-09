using System.Text;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationCheckpoints(ObservationTransactions transactions, ObservationTrimmer trimmer, ILogger logger)
{
    private const string TokenField = "token";

    public async Task<ObservationCheckpointStatus> CheckpointAsync(Guid instanceId, Guid sessionId, long q, StreamId resumeId,
        bool complete, string json, long shareBytes, CancellationToken ct)
    {
        var s = ObservationValues.Session(sessionId);
        var ckpt = ObservationKeys.Checkpoint(instanceId);
        var token = Guid.NewGuid().ToString("N");
        var status = await transactions.RetryAsync(instanceId, "checkpoint", async () =>
        {
            var snap = await transactions.ReadWithCheckpointAsync(instanceId, ct).ConfigureAwait(false);
            if (snap.Get("s") != s) return (true, ObservationCheckpointStatus.NotCurrent);
            if (snap.GetCheckpoint("s") == s && ObservationValues.Num(snap.GetCheckpoint("q")) > q)
                return (true, ObservationCheckpointStatus.Older);
            if (!StreamId.TryParse(snap.Get("openId"), out var openId) || !StreamId.TryParse(snap.Get("lastId"), out var lastId)
                || resumeId < openId || resumeId > lastId)
                return (true, ObservationCheckpointStatus.ResumeOutOfRange);
            if (Encoding.UTF8.GetByteCount(json) * 2L > shareBytes) return (true, ObservationCheckpointStatus.TooLarge);

            var tx = transactions.Db.CreateTransaction();
            tx.AddCondition(Condition.HashEqual(ckpt, TokenField, snap.GetCheckpoint(TokenField) ?? RedisValue.Null));
            _ = tx.KeyDeleteAsync(ckpt);
            _ = tx.HashSetAsync(ckpt,
            [
                new("s", s), new("q", q), new("resumeId", resumeId.ToString()), new("complete", complete ? 1 : 0),
                new("at", snap.NowMs), new(TokenField, token), new("json", json),
            ]);
            return (await transactions.CommitAsync(tx, ct).ConfigureAwait(false), ObservationCheckpointStatus.Accepted);
        }, ct).ConfigureAwait(false);
        if (status != ObservationCheckpointStatus.Accepted) return status;

        var db = transactions.Db;
        var usage = await db.ExecuteAsync("MEMORY", "USAGE", ckpt, "SAMPLES", "0").WaitAsync(ct).ConfigureAwait(false);
        var bytes = ObservationValues.UsageOf(usage);
        var label = db.CreateTransaction();
        label.AddCondition(Condition.HashEqual(ckpt, TokenField, token));
        _ = label.HashSetAsync(ckpt, "bytes", bytes);
        if (!await transactions.CommitAsync(label, ct).ConfigureAwait(false)) return ObservationCheckpointStatus.Accepted;

        await trimmer.TrimToShareAsync(instanceId, shareBytes, ct).ConfigureAwait(false);
        var stored = (string?)await db.HashGetAsync(ckpt, TokenField).WaitAsync(ct).ConfigureAwait(false);
        return stored is null ? ObservationCheckpointStatus.TooLarge : ObservationCheckpointStatus.Accepted;
    }

    public Task<bool> RequestCheckpointAsync(Guid instanceId, TimeSpan minInterval, CancellationToken ct) =>
        transactions.RetryAsync(instanceId, "ckptReq", async () =>
        {
            var snap = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
            if (!snap.Exists) return (true, false);
            if (snap.Long("ckptReq") > snap.NowMs - (long)minInterval.TotalMilliseconds) return (true, false);

            var tx = transactions.Guarded(snap, ObservationKeys.Cur(instanceId));
            _ = tx.HashSetAsync(ObservationKeys.Cur(instanceId), [new("ckptReq", snap.NowMs), ObservationTransactions.Rev()]);
            return (await transactions.CommitAsync(tx, ct).ConfigureAwait(false), true);
        }, ct);

    public Task<bool> ForgetAsync(Guid instanceId, TimeSpan dormantAfter, CancellationToken ct) =>
        transactions.RetryAsync(instanceId, "forget", async () =>
        {
            var snap = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
            if (snap.Exists && snap.Get("s") is null)
            {
                if (snap.Long("nextGen") >= snap.NowMs - (long)dormantAfter.TotalMilliseconds) return (true, false);
            }
            else if (snap.Exists)
            {
                if (snap.Get("closed") != "1") return (true, false);
                if (!ObservationValues.TryLong(snap.Get("closedAt"), out var closedAt)
                    || closedAt >= snap.NowMs - (long)dormantAfter.TotalMilliseconds)
                    return (true, false);
            }

            var tx = transactions.Guarded(snap, ObservationKeys.Cur(instanceId));
            _ = tx.KeyDeleteAsync(ObservationKeys.All(instanceId));
            return (await transactions.CommitAsync(tx, ct).ConfigureAwait(false), true);
        }, ct);

    public async Task<ObservationCursor?> ReadCursorAsync(Guid instanceId, CancellationToken ct) =>
        ObservationValues.ParseCursor(instanceId, await ReadHashAsync(ObservationKeys.Cur(instanceId), ct).ConfigureAwait(false),
            logger);

    public async Task<ObservationCheckpointRecord?> ReadCheckpointAsync(Guid instanceId, CancellationToken ct)
    {
        var fields = await ReadHashAsync(ObservationKeys.Checkpoint(instanceId), ct).ConfigureAwait(false);
        if (fields.Count == 0) return null;
        if (ObservationValues.ParseSession(fields.GetValueOrDefault("s")) is not { } session
            || !StreamId.TryParse(fields.GetValueOrDefault("resumeId"), out var resumeId))
        {
            logger.LogWarning("Observation checkpoint for {InstanceId} is incomplete; treating it as absent.", instanceId);
            return null;
        }

        return new ObservationCheckpointRecord(
            session,
            Long(fields, "q"),
            resumeId,
            fields.GetValueOrDefault("complete") == "1",
            Long(fields, "bytes"),
            DateTimeOffset.FromUnixTimeMilliseconds(Long(fields, "at")),
            fields.GetValueOrDefault("json", string.Empty));
    }

    private async Task<Dictionary<string, string>> ReadHashAsync(RedisKey key, CancellationToken ct) =>
        ObservationValues.ToFields(await transactions.Db.HashGetAllAsync(key).WaitAsync(ct).ConfigureAwait(false));

    private static long Long(Dictionary<string, string> fields, string name) => ObservationValues.Num(fields.GetValueOrDefault(name));
}
