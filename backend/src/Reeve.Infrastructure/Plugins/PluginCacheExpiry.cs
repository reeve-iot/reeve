using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginCacheExpiry(TimeProvider timeProvider)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    internal const int BatchSize = 100;

    private long dueAt = long.MinValue;

    public async Task RemoveWhenDueAsync(ReeveDbContext db, CancellationToken ct)
    {
        var now = timeProvider.GetTimestamp();
        var due = Interlocked.Read(ref dueAt);
        var next = now + (long)(Interval.TotalSeconds * timeProvider.TimestampFrequency);
        if (now < due || Interlocked.CompareExchange(ref dueAt, next, due) != due)
        {
            return;
        }

        var removed = await db.Database.ExecuteSqlAsync($"""
            DELETE FROM integration.plugin_cache_entries
            WHERE (instance_id, key) IN (
                SELECT instance_id, key FROM integration.plugin_cache_entries
                WHERE expires_at_utc <= now()
                LIMIT {BatchSize}
                FOR UPDATE SKIP LOCKED)
            """, ct).ConfigureAwait(false);
        if (removed == BatchSize)
        {
            Interlocked.Exchange(ref dueAt, now);
        }
    }
}
