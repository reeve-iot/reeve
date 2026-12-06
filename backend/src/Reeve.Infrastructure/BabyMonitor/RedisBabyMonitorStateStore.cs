using Reeve.Application.BabyMonitor.Evaluation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class RedisBabyMonitorStateStore(IConnectionMultiplexer redis, TimeProvider time) : IBabyMonitorStateStore
{
    internal static readonly TimeSpan CommitTimeout = TimeSpan.FromSeconds(2);
    public async Task<BabyMonitorStateRead> ReadAsync(Guid profileId, CancellationToken ct)
    {
        var raw = (string?)await redis.GetDatabase().StringGetAsync(BabyMonitorRedisKeys.State(profileId)).WaitAsync(ct);
        return new(raw, BabyMonitorStateJson.TryDeserialize(raw));
    }
    public async Task<BabyMonitorCommitOutcome> TryCommitAsync(Guid profileId, string? expectedRaw, BabyMonitorStoredState next, TimeSpan ttl, IReadOnlyCollection<Guid> lapsedSessionIds, CancellationToken ct)
    {
        var db = redis.GetDatabase(); var key = BabyMonitorRedisKeys.State(profileId); var json = BabyMonitorStateJson.Serialize(next); var tx = db.CreateTransaction();
        var set = tx.StringSetAsync(key, json, new Expiration(ttl), expectedRaw is null ? ValueCondition.NotExists : ValueCondition.Equal(expectedRaw));
        if (lapsedSessionIds.Count > 0) _ = tx.HashDeleteAsync(BabyMonitorRedisKeys.SessionIndex(profileId), lapsedSessionIds.Select(x => (RedisValue)x.ToString("N")).ToArray());
        try
        {
            if (!await tx.ExecuteAsync().WaitAsync(CommitTimeout, time, CancellationToken.None)) throw new InvalidOperationException("The baby monitor state transaction was aborted.");
            return await set ? BabyMonitorCommitOutcome.Committed : BabyMonitorCommitOutcome.Lost;
        }
        catch (Exception ex) when (ex is TimeoutException or RedisConnectionException)
        {
            return (string?)await db.StringGetAsync(key).WaitAsync(CommitTimeout, time, CancellationToken.None) == json ? BabyMonitorCommitOutcome.Committed : BabyMonitorCommitOutcome.Lost;
        }
    }
    public async Task<bool> TryDeleteIdleAsync(Guid profileId, string? expectedRaw, CancellationToken ct)
    {
        var key = BabyMonitorRedisKeys.State(profileId); var db = redis.GetDatabase();
        if (expectedRaw is null && !await db.KeyExistsAsync(BabyMonitorRedisKeys.Stream(profileId)).WaitAsync(ct)) return false;
        var tx = db.CreateTransaction();
        tx.AddCondition(expectedRaw is null ? Condition.KeyNotExists(key) : Condition.StringEqual(key, expectedRaw));
        tx.AddCondition(Condition.KeyNotExists(BabyMonitorRedisKeys.SessionIndex(profileId)));
        _ = tx.KeyDeleteAsync(key); _ = tx.KeyDeleteAsync(BabyMonitorRedisKeys.Stream(profileId)); return await tx.ExecuteAsync().WaitAsync(ct);
    }
    public Task MarkAliveAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled(ct);
        return redis.GetDatabase().StringSetAsync(BabyMonitorRedisKeys.EvaluatorAlive, now.ToUnixTimeMilliseconds(), TimeSpan.FromSeconds(300), false, When.Always, CommandFlags.None).WaitAsync(ct);
    }
}
