using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginInstanceCacheJanitor(IConnectionMultiplexer redis, ILogger<PluginInstanceCacheJanitor> logger)
{
    internal const int MaxKeysPerInstance = 100_000;

    private const int ScanPageSize = 500;

    public async Task ForgetInstanceAsync(Guid instanceId, CancellationToken ct)
    {
        var pattern = PluginDistributedCache.NamespacePrefix(instanceId) + "*";
        var db = redis.GetDatabase();
        var taken = 0;
        var leftOver = false;
        try
        {
            foreach (var server in redis.GetServers().Where(server => !server.IsReplica))
            {
                if (!server.IsConnected)
                {
                    logger.LogWarning(
                        "Redis primary {Endpoint} is not connected; the cache keys of deleted plugin instance {InstanceId} on it stay until their TTL expires.",
                        server.EndPoint, instanceId);
                    continue;
                }

                var page = new List<RedisKey>(ScanPageSize);
                await foreach (var key in server.KeysAsync(pattern: pattern, pageSize: ScanPageSize).WithCancellation(ct).ConfigureAwait(false))
                {
                    if (taken == MaxKeysPerInstance)
                    {
                        leftOver = true;
                        break;
                    }

                    page.Add(key);
                    taken++;
                    if (page.Count == ScanPageSize)
                    {
                        await DeleteAsync(db, page).ConfigureAwait(false);
                    }
                }

                await DeleteAsync(db, page).ConfigureAwait(false);
                if (leftOver)
                {
                    logger.LogWarning(
                        "Plugin instance {InstanceId} left more than {Limit} cache keys; the rest stay until their TTL expires.",
                        instanceId, MaxKeysPerInstance);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning(ex,
                "The cache keys of deleted plugin instance {InstanceId} could not all be removed; the rest stay until their TTL expires.",
                instanceId);
        }
    }

    private static async Task DeleteAsync(IDatabase db, List<RedisKey> page)
    {
        if (page.Count == 0) return;
        await Task.WhenAll(page.Select(key => db.KeyDeleteAsync(key))).ConfigureAwait(false);
        page.Clear();
    }
}
