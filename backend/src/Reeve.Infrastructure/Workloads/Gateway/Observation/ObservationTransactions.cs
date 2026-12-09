using System.Globalization;
using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationTransactions(ObservationRedisConnection connection, ObservationMetrics metrics)
{
    public const int MaxAttempts = 16;
    private static readonly RedisValue[] CheckpointGuardFields = ["s", "q", "token"];
    private long _conflicts;

    public IDatabase Db => connection.Database;

    public long Conflicts => Interlocked.Read(ref _conflicts);

    public Task<ObservationSnapshot> ReadAsync(Guid instanceId, CancellationToken ct) => ReadAsync(instanceId, false, ct);

    public Task<ObservationSnapshot> ReadWithCheckpointAsync(Guid instanceId, CancellationToken ct) => ReadAsync(instanceId, true, ct);

    private async Task<ObservationSnapshot> ReadAsync(Guid instanceId, bool withCheckpoint, CancellationToken ct)
    {
        var batch = Db.CreateBatch();
        var cur = batch.HashGetAllAsync(ObservationKeys.Cur(instanceId));
        var ckpt = withCheckpoint
            ? batch.HashGetAsync(ObservationKeys.Checkpoint(instanceId), CheckpointGuardFields)
            : Task.FromResult<RedisValue[]>([]);
        var time = batch.ExecuteAsync("TIME");
        batch.Execute();
        await Task.WhenAll(cur, ckpt, time).WaitAsync(ct).ConfigureAwait(false);
        var nowMs = ObservationValues.TimeMs(time.Result);
        var checkpoint = ckpt.Result.Select((value, i) => (Name: ((string)CheckpointGuardFields[i])!, Value: (string?)value))
            .Where(f => f.Value is not null)
            .ToDictionary(f => f.Name, f => f.Value!);
        return new ObservationSnapshot(ObservationValues.ToFields(cur.Result), checkpoint, nowMs);
    }

    public async Task<(StreamId LastId, long Length)> ReadStreamEndAsync(RedisKey stream, CancellationToken ct)
    {
        try
        {
            var info = await Db.StreamInfoAsync(stream).WaitAsync(ct).ConfigureAwait(false);
            return (StreamId.Parse(((string)info.LastGeneratedId)!), info.Length);
        }
        catch (RedisServerException e) when (e.Message.Contains("no such key", StringComparison.OrdinalIgnoreCase))
        {
            return (StreamId.Zero, 0);
        }
    }

    public ITransaction Guarded(ObservationSnapshot snap, RedisKey cur)
    {
        var tx = Db.CreateTransaction();
        tx.AddCondition(snap.Exists
            ? Condition.HashEqual(cur, "rev", snap.Get("rev") ?? RedisValue.Null)
            : Condition.KeyNotExists(cur));
        return tx;
    }

    public async Task<bool> CommitAsync(ITransaction tx, CancellationToken ct)
    {
        var committed = await tx.ExecuteAsync().WaitAsync(ct).ConfigureAwait(false);
        if (!committed) CountConflict();
        return committed;
    }

    public void CountConflict() => Interlocked.Increment(ref _conflicts);

    public static async Task<bool> AnyRefusedAsync(IReadOnlyCollection<Task<RedisValue>> adds)
    {
        var refused = false;
        foreach (var add in adds)
        {
            try
            {
                await add.ConfigureAwait(false);
            }
            catch (RedisServerException)
            {
                refused = true;
            }
        }

        return refused;
    }

    public async Task<T> RetryAsync<T>(Guid instanceId, string operation, Func<Task<(bool Committed, T Value)>> attempt,
        CancellationToken ct)
    {
        for (var i = 0; i < MaxAttempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (committed, value) = await attempt().ConfigureAwait(false);
            if (committed) return value;
            metrics.TransactionRetry(operation);
        }

        throw new ObservationStoreContentionException(instanceId, operation, MaxAttempts);
    }

    public static async Task ThrowIfRejectedAsync(Guid instanceId, string operation, IReadOnlyCollection<Task<RedisValue>> adds)
    {
        if (adds.Count == 0) return;
        try
        {
            await Task.WhenAll(adds).ConfigureAwait(false);
        }
        catch (RedisServerException e)
        {
            throw new ObservationStoreCorruptionException(instanceId, operation,
                "Redis refused a stream id chosen after the last id read, so the stream holds a later entry than was read",
                committed: true, e);
        }
    }

    public static StreamId RecordedLastId(ObservationSnapshot snap, Guid instanceId, string operation) =>
        StreamId.TryParse(snap.Get("lastId"), out var lastId)
            ? lastId
            : throw new ObservationStoreCorruptionException(instanceId, operation, "cur has no valid lastId", committed: false, null);

    public static HashEntry Rev() => new("rev", Guid.NewGuid().ToString("N"));

    public static string PermissionField(string s, string nonce) => $"w:{s}:{nonce}";

    public static string NewNonce() => Guid.NewGuid().ToString("N");
}

internal sealed record ObservationSnapshot(Dictionary<string, string> Fields, Dictionary<string, string> Checkpoint, long NowMs)
{
    public bool Exists => Fields.Count > 0;

    public string? Get(string field) => Fields.GetValueOrDefault(field);

    public long Long(string field) => ObservationValues.Num(Get(field));

    public string? GetCheckpoint(string field) => Checkpoint.GetValueOrDefault(field);

    public IEnumerable<string> PermissionFields => Fields.Keys.Where(k => k.StartsWith("w:", StringComparison.Ordinal));

    public string? Nonce(string s)
    {
        var prefix = $"w:{s}:";
        return PermissionFields.FirstOrDefault(k => k.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
    }
}

internal static class ObservationValues
{
    public static Dictionary<string, string> ToFields(HashEntry[] entries) =>
        entries.ToDictionary(e => ((string)e.Name)!, e => (string?)e.Value ?? string.Empty);

    public static long TimeMs(RedisResult time)
    {
        var parts = ((RedisResult[])time)!;
        return (long)parts[0] * 1000 + (long)parts[1] / 1000;
    }

    public static ObservationCursor? ParseCursor(Guid instanceId, Dictionary<string, string> fields, ILogger logger)
    {
        if (!fields.ContainsKey("s")) return null;
        if (ParseSession(fields.GetValueOrDefault("s")) is not { } session
            || !StreamId.TryParse(fields.GetValueOrDefault("openId"), out var openId)
            || !StreamId.TryParse(fields.GetValueOrDefault("lastId"), out var lastId))
        {
            logger.LogWarning("Observation cursor for {InstanceId} is incomplete; treating it as absent.", instanceId);
            return null;
        }

        return new ObservationCursor(
            session,
            Num(fields.GetValueOrDefault("gen")),
            openId,
            lastId,
            Num(fields.GetValueOrDefault("lastQ")),
            Num(fields.GetValueOrDefault("hwQ")),
            DateTimeOffset.FromUnixTimeMilliseconds(Num(fields.GetValueOrDefault("hwAt"))),
            fields.GetValueOrDefault("closed") == "1",
            TryLong(fields.GetValueOrDefault("closedLast"), out var last) ? last : null,
            TryLong(fields.GetValueOrDefault("closedAt"), out var closedAt) ? DateTimeOffset.FromUnixTimeMilliseconds(closedAt) : null,
            fields.GetValueOrDefault("tainted", string.Empty),
            fields.GetValueOrDefault("pending", string.Empty),
            TryLong(fields.GetValueOrDefault("pendingGen"), out var pendingGen) ? pendingGen : null,
            fields.GetValueOrDefault("paused", string.Empty),
            Num(fields.GetValueOrDefault("maxEntry")),
            fields.GetValueOrDefault("opt", string.Empty),
            Num(fields.GetValueOrDefault("ckptReq")));
    }

    public static string Session(Guid sessionId) => sessionId.ToString("N");

    public static Guid? ParseSession(string? text) => Guid.TryParseExact(text, "N", out var id) ? id : null;

    public static long UsageOf(RedisResult raw) => raw.IsNull ? 0 : (long)raw;

    public static long Num(string? text) => TryLong(text, out var n) ? n : 0;

    public static bool TryLong(string? text, out long value) =>
        long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}
