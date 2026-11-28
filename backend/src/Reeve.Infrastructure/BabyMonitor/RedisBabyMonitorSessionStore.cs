using System.Text.Json;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Reeve.Application.BabyMonitor;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class RedisBabyMonitorSessionStore(IConnectionMultiplexer redis, IOptions<BabyMonitorOptions> options) : IBabyMonitorSessionStore
{
    private const int MaxCreateAttempts = 5;
    private sealed record Stored(Guid UserId, string InstallationId);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private TimeSpan Ttl => TimeSpan.FromSeconds(options.Value.SessionTtlSeconds);

    public async Task<Guid> CreateAsync(Guid profileId, Guid userId, string installationId, CancellationToken cancellationToken)
    {
        var db = redis.GetDatabase();
        var index = BabyMonitorRedisKeys.SessionIndex(profileId);
        for (var attempt = 0; attempt < MaxCreateAttempts; attempt++)
        {
            var existing = await db.HashGetAllAsync(index).WaitAsync(cancellationToken);
            var decoded = existing.Select(entry =>
            {
                var validId = Guid.TryParseExact(entry.Name.ToString(), "N", out var entryId);
                return (entry.Name, Id: entryId, ValidId: validId, Value: Decode(entry.Value));
            }).ToArray();
            var live = await Task.WhenAll(decoded.Select(async entry =>
            {
                if (!entry.ValidId || entry.Value is null) return false;
                var raw = await db.StringGetAsync(BabyMonitorRedisKeys.Session(profileId, entry.Id)).WaitAsync(cancellationToken);
                return Decode(raw) is not null;
            })).ConfigureAwait(false);
            var replaced = decoded.Where(entry => entry.ValidId && entry.Value is { } value
                    && value.UserId == userId && value.InstallationId == installationId)
                .Select(entry => entry.Id).ToHashSet();
            var liveCount = live.Select((isLive, i) => (isLive, Entry: decoded[i]))
                .Where(item => item.isLive && !replaced.Contains(item.Entry.Id))
                .Select(item => item.Entry.Id).Distinct().Count();
            if (liveCount >= options.Value.MaxSessionsPerProfile)
                throw new BabyMonitorSessionLimitException();

            var id = Guid.NewGuid();
            var encoded = Encode(new Stored(userId, installationId));
            var transaction = db.CreateTransaction();
            transaction.AddCondition(Condition.HashLengthEqual(index, existing.Length));
            foreach (var entry in existing)
                transaction.AddCondition(Condition.HashEqual(index, entry.Name, entry.Value));
            foreach (var old in replaced)
            {
                _ = transaction.KeyDeleteAsync(BabyMonitorRedisKeys.Session(profileId, old));
                _ = transaction.HashDeleteAsync(index, old.ToString("N"));
            }
            _ = transaction.StringSetAsync(BabyMonitorRedisKeys.Session(profileId, id), encoded, Ttl);
            _ = transaction.HashSetAsync(index, id.ToString("N"), encoded);
            _ = transaction.KeyExpireAsync(index, Ttl * 2);
            if (await transaction.ExecuteAsync().WaitAsync(cancellationToken)) return id;
        }
        throw new BabyMonitorUnavailableException(new RedisException("Session index contention exceeded the retry limit."));
    }

    public async Task<BabyMonitorSessionRecord?> GetAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken)
    {
        var raw = await redis.GetDatabase().StringGetAsync(BabyMonitorRedisKeys.Session(profileId, sessionId)).WaitAsync(cancellationToken);
        return Decode(raw) is { } value ? new(sessionId, value.UserId, value.InstallationId) : null;
    }

    public async Task<bool> TryRenewAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken)
    {
        var db = redis.GetDatabase();
        var transaction = db.CreateTransaction();
        var renewed = transaction.KeyExpireAsync(BabyMonitorRedisKeys.Session(profileId, sessionId), Ttl);
        _ = transaction.KeyExpireAsync(BabyMonitorRedisKeys.SessionIndex(profileId), Ttl * 2);
        await transaction.ExecuteAsync().WaitAsync(cancellationToken);
        return await renewed;
    }

    public async Task DeleteAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken)
    {
        var transaction = redis.GetDatabase().CreateTransaction();
        _ = transaction.KeyDeleteAsync(BabyMonitorRedisKeys.Session(profileId, sessionId));
        _ = transaction.HashDeleteAsync(BabyMonitorRedisKeys.SessionIndex(profileId), sessionId.ToString("N"));
        await transaction.ExecuteAsync().WaitAsync(cancellationToken);
    }

    public async Task<BabyMonitorSessionList> ListAsync(Guid profileId, CancellationToken cancellationToken)
    {
        var db = redis.GetDatabase();
        var index = BabyMonitorRedisKeys.SessionIndex(profileId);
        var entries = await db.HashGetAllAsync(index).WaitAsync(cancellationToken);
        if (entries.Length == 0) return BabyMonitorSessionList.Empty;
        var transaction = db.CreateTransaction();
        var probes = new List<(Guid Id, Stored? Value, Task<bool> Exists, Task<bool> Indexed)>();
        foreach (var entry in entries)
        {
            if (!Guid.TryParseExact(entry.Name.ToString(), "N", out var id)) continue;
            probes.Add((id, Decode(entry.Value), transaction.KeyExistsAsync(BabyMonitorRedisKeys.Session(profileId, id)), transaction.HashExistsAsync(index, entry.Name)));
        }
        await transaction.ExecuteAsync().WaitAsync(cancellationToken);
        var live = new List<BabyMonitorSessionRecord>();
        var lapsed = new List<BabyMonitorSessionRecord>();
        foreach (var probe in probes)
        {
            if (probe.Value is not { } value) continue;
            var record = new BabyMonitorSessionRecord(probe.Id, value.UserId, value.InstallationId);
            if (await probe.Exists) live.Add(record);
            else if (await probe.Indexed) lapsed.Add(record);
        }
        return new(live, lapsed);
    }

    private static string Encode(Stored value) => JsonSerializer.Serialize(value, JsonOptions);
    private static Stored? Decode(RedisValue value)
    {
        if (value.IsNullOrEmpty) return null;
        try { return JsonSerializer.Deserialize<Stored>(value.ToString(), JsonOptions); }
        catch (JsonException) { return null; }
    }
}
