using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginMemoryCache : IMemoryCache
{
    internal const int DefaultMaxEntries = 10_000;

    private readonly MemoryCache inner;

    public PluginMemoryCache(int maxEntries = DefaultMaxEntries, TimeProvider? time = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        inner = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = maxEntries,
            Clock = time is null ? null : new TimeProviderClock(time),
        });
    }

    public ICacheEntry CreateEntry(object key) => new DefaultSizedEntry(inner.CreateEntry(key));

    public bool TryGetValue(object key, out object? value) => inner.TryGetValue(key, out value);

    public void Remove(object key) => inner.Remove(key);

    public void Dispose() => inner.Dispose();

    private sealed class TimeProviderClock(TimeProvider time) : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }

    private sealed class DefaultSizedEntry(ICacheEntry entry) : ICacheEntry
    {
        public object Key => entry.Key;
        public object? Value { get => entry.Value; set => entry.Value = value; }
        public DateTimeOffset? AbsoluteExpiration { get => entry.AbsoluteExpiration; set => entry.AbsoluteExpiration = value; }
        public TimeSpan? AbsoluteExpirationRelativeToNow { get => entry.AbsoluteExpirationRelativeToNow; set => entry.AbsoluteExpirationRelativeToNow = value; }
        // A pass-through of the plugin's own option; the cache holds nothing derived from the database.
        public TimeSpan? SlidingExpiration { get => entry.SlidingExpiration; set => entry.SlidingExpiration = value; }
        public IList<IChangeToken> ExpirationTokens => entry.ExpirationTokens;
        public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks => entry.PostEvictionCallbacks;
        public CacheItemPriority Priority { get => entry.Priority; set => entry.Priority = value; }
        public long? Size { get => entry.Size; set => entry.Size = value; }

        public void Dispose()
        {
            entry.Size = Math.Max(entry.Size ?? 1, 1);
            entry.Dispose();
        }
    }
}
