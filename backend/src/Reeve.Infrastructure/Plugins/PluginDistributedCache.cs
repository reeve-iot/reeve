using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginDistributedCache(IServiceScopeFactory scopes, PluginCacheExpiry expiry, Guid instanceId) : IPluginDistributedCache
{
    internal static readonly TimeSpan MaxTtl = TimeSpan.FromDays(30);

    public Task<string?> GetAsync(string key, CancellationToken ct) => QueryAsync(db => db.PluginCacheEntries.AsNoTracking()
        .Where(entry => entry.InstanceId == instanceId && entry.Key == key && entry.ExpiresAtUtc > DateTimeOffset.UtcNow)
        .Select(entry => entry.Value)
        .FirstOrDefaultAsync(ct));

    public Task SetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct) =>
        WriteAsync(key, value, ttl, replacesLiveValue: true, ct);

    public Task<bool> TrySetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct) =>
        WriteAsync(key, value, ttl, replacesLiveValue: false, ct);

    public Task<string?> GetDeleteAsync(string key, CancellationToken ct) => QueryAsync(async db =>
        (await db.Database.SqlQuery<string>($"""
            DELETE FROM integration.plugin_cache_entries
            WHERE instance_id = {instanceId} AND key = {key} AND expires_at_utc > now()
            RETURNING value AS "Value"
            """).ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault());

    public Task RemoveAsync(string key, CancellationToken ct) => QueryAsync(db => db.PluginCacheEntries
        .Where(entry => entry.InstanceId == instanceId && entry.Key == key)
        .ExecuteDeleteAsync(ct));

    internal static TimeSpan EffectiveTtl(TimeSpan? ttl) => ttl is { } t && t > TimeSpan.Zero && t < MaxTtl ? t : MaxTtl;

    private Task<bool> WriteAsync(string key, string value, TimeSpan? ttl, bool replacesLiveValue, CancellationToken ct) =>
        QueryAsync(async db =>
        {
            await expiry.RemoveWhenDueAsync(db, ct).ConfigureAwait(false);
            return await db.Database.ExecuteSqlAsync($"""
                INSERT INTO integration.plugin_cache_entries AS entry (instance_id, key, value, expires_at_utc)
                VALUES ({instanceId}, {key}, {value}, now() + {EffectiveTtl(ttl)})
                ON CONFLICT (instance_id, key) DO UPDATE SET value = excluded.value, expires_at_utc = excluded.expires_at_utc
                WHERE {replacesLiveValue} OR entry.expires_at_utc <= now()
                """, ct).ConfigureAwait(false) == 1;
        });

    private async Task<T> QueryAsync<T>(Func<ReeveDbContext, Task<T>> query)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<ReeveDbContext>()).ConfigureAwait(false);
    }
}
