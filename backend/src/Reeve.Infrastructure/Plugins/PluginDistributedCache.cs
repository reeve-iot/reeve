using Reeve.PluginAbstractions;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginDistributedCache(IConnectionMultiplexer redis, Guid instanceId) : IPluginDistributedCache
{
    internal static readonly TimeSpan MaxTtl = TimeSpan.FromDays(30);
    private readonly IDatabase db = redis.GetDatabase();
    private string Key(string key) => NamespacePrefix(instanceId) + key;

    internal static string NamespacePrefix(Guid instanceId) => $"plugin:{instanceId:D}:";

    public async Task<string?> GetAsync(string key, CancellationToken ct)
        => await db.StringGetAsync(Key(key)) is { IsNull: false } v ? v.ToString() : null;

    public Task SetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
        => db.StringSetAsync(Key(key), value, EffectiveTtl(ttl), false, When.Always, CommandFlags.None);

    public Task<bool> TrySetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct)
        => db.StringSetAsync(Key(key), value, EffectiveTtl(ttl), false, When.NotExists, CommandFlags.None);

    public async Task<string?> GetDeleteAsync(string key, CancellationToken ct)
        => await db.StringGetDeleteAsync(Key(key)) is { IsNull: false } v ? v.ToString() : null;

    public Task RemoveAsync(string key, CancellationToken ct) => db.KeyDeleteAsync(Key(key));

    internal static TimeSpan EffectiveTtl(TimeSpan? ttl) => ttl is { } t && t > TimeSpan.Zero && t < MaxTtl ? t : MaxTtl;
}
