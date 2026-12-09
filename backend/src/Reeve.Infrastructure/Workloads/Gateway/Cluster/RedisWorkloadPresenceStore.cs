using System.Text.Json;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed class RedisWorkloadPresenceStore(
    Lazy<IConnectionMultiplexer> redis,
    ILogger<RedisWorkloadPresenceStore> logger) : IWorkloadPresenceStore
{
    private static readonly TimeSpan EntryTtl = TimeSpan.FromHours(1);
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly Lazy<IDatabase> _database = new(() => redis.Value.GetDatabase());

    internal static string EntryKey(Guid instanceId) => $"reeve:workload:presence:{instanceId:N}";
    internal const string IndexKey = "reeve:workload:presence:instances";

    public async ValueTask UpsertAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(entry, JsonOpts);
        var tx = _database.Value.CreateTransaction();
        _ = tx.StringSetAsync(EntryKey(entry.InstanceId), json, EntryTtl);
        _ = tx.SetAddAsync(IndexKey, entry.InstanceId.ToString("N"));
        await tx.ExecuteAsync().ConfigureAwait(false);
    }

    public async ValueTask<bool> TryCreateAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(entry, JsonOpts);
        var tx = _database.Value.CreateTransaction();
        tx.AddCondition(Condition.KeyNotExists(EntryKey(entry.InstanceId)));
        _ = tx.StringSetAsync(EntryKey(entry.InstanceId), json, EntryTtl);
        _ = tx.SetAddAsync(IndexKey, entry.InstanceId.ToString("N"));
        return await tx.ExecuteAsync().ConfigureAwait(false);
    }

    public async ValueTask<bool> UpsertIfSessionAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default)
    {
        var current = await _database.Value.StringGetAsync(EntryKey(entry.InstanceId)).ConfigureAwait(false);
        if (current.IsNullOrEmpty)
        {
            return false;
        }

        if (Deserialize(((string)current)!) is not { } stored || stored.SessionId != entry.SessionId)
        {
            return false;
        }

        var json = JsonSerializer.Serialize(entry, JsonOpts);
        var tx = _database.Value.CreateTransaction();
        tx.AddCondition(Condition.StringEqual(EntryKey(entry.InstanceId), current));
        _ = tx.StringSetAsync(EntryKey(entry.InstanceId), json, EntryTtl);
        _ = tx.SetAddAsync(IndexKey, entry.InstanceId.ToString("N"));
        return await tx.ExecuteAsync().ConfigureAwait(false);
    }

    public async ValueTask<WorkloadPresenceEntry?> TryGetAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var value = await _database.Value.StringGetAsync(EntryKey(instanceId)).ConfigureAwait(false);
        return value.IsNullOrEmpty ? null : Deserialize(((string)value)!);
    }

    public async ValueTask<IReadOnlyList<WorkloadPresenceEntry>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        var members = await _database.Value.SetMembersAsync(IndexKey).ConfigureAwait(false);
        if (members.Length == 0)
        {
            return [];
        }

        var keys = members.Select(m => (RedisKey)EntryKey(Guid.ParseExact(((string)m)!, "N"))).ToArray();
        var values = await _database.Value.StringGetAsync(keys).ConfigureAwait(false);

        var result = new List<WorkloadPresenceEntry>(values.Length);
        var staleIndexMembers = new List<RedisValue>();
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i].IsNullOrEmpty)
            {
                staleIndexMembers.Add(members[i]);
                continue;
            }

            if (Deserialize(((string)values[i])!) is { } entry)
            {
                result.Add(entry);
            }
        }

        if (staleIndexMembers.Count > 0)
        {
            _ = _database.Value.SetRemoveAsync(IndexKey, staleIndexMembers.ToArray());
        }

        return result;
    }

    public async ValueTask RemoveAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        try
        {
            var tx = _database.Value.CreateTransaction();
            _ = tx.KeyDeleteAsync(EntryKey(instanceId));
            _ = tx.SetRemoveAsync(IndexKey, instanceId.ToString("N"));
            await tx.ExecuteAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove workload presence for instance {InstanceId}.", instanceId);
        }
    }

    public async ValueTask<bool> RemoveIfSessionAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        try
        {
            var current = await _database.Value.StringGetAsync(EntryKey(instanceId)).ConfigureAwait(false);
            if (current.IsNullOrEmpty)
            {
                return false;
            }

            if (Deserialize(((string)current)!) is not { } entry || entry.SessionId != sessionId)
            {
                return false;
            }

            var tx = _database.Value.CreateTransaction();
            tx.AddCondition(Condition.StringEqual(EntryKey(instanceId), current));
            _ = tx.KeyDeleteAsync(EntryKey(instanceId));
            _ = tx.SetRemoveAsync(IndexKey, instanceId.ToString("N"));
            return await tx.ExecuteAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to conditionally remove workload presence for instance {InstanceId}.", instanceId);
            return false;
        }
    }

    private WorkloadPresenceEntry? Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<WorkloadPresenceEntry>(json, JsonOpts);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize a workload presence entry; treating as absent.");
            return null;
        }
    }
}
