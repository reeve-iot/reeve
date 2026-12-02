using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolDistributedCache(Guid instanceId, HostCalls calls) : IPluginDistributedCache
{
    public async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        var answer = await calls.CallAsync(
            HostTargets.CacheGet,
            new CacheGetRequest(instanceId, key),
            PoolPluginJson.Default.CacheGetRequest,
            PoolPluginJson.Default.CacheValueResponse,
            ct).ConfigureAwait(false);
        return answer.Value;
    }

    public async Task<string?> GetDeleteAsync(string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        var answer = await calls.CallAsync(
            HostTargets.CacheGetDelete,
            new CacheGetRequest(instanceId, key),
            PoolPluginJson.Default.CacheGetRequest,
            PoolPluginJson.Default.CacheValueResponse,
            ct).ConfigureAwait(false);
        return answer.Value;
    }

    public Task SetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        return calls.CallAsync(
            HostTargets.CacheSet,
            new CacheSetRequest(instanceId, key, value, Milliseconds(ttl)),
            PoolPluginJson.Default.CacheSetRequest,
            PoolProtocolJson.Default.PoolEmpty,
            ct);
    }

    public async Task<bool> TrySetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        var answer = await calls.CallAsync(
            HostTargets.CacheTrySet,
            new CacheSetRequest(instanceId, key, value, Milliseconds(ttl)),
            PoolPluginJson.Default.CacheSetRequest,
            PoolPluginJson.Default.CacheTrySetResponse,
            ct).ConfigureAwait(false);
        return answer.Set;
    }

    public Task RemoveAsync(string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        return calls.CallAsync(
            HostTargets.CacheRemove,
            new CacheRemoveRequest(instanceId, key),
            PoolPluginJson.Default.CacheRemoveRequest,
            PoolProtocolJson.Default.PoolEmpty,
            ct);
    }

    private static long? Milliseconds(TimeSpan? ttl)
    {
        if (ttl is not { } value)
        {
            return null;
        }

        var milliseconds = value.Ticks / TimeSpan.TicksPerMillisecond;
        return value.Ticks % TimeSpan.TicksPerMillisecond > 0 ? milliseconds + 1 : milliseconds;
    }
}
