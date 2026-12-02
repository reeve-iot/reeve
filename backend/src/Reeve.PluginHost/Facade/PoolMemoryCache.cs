using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolMemoryCache : IMemoryCache
{
    public const int MaxEntries = 10_000;

    private readonly MemoryCache inner = new(new MemoryCacheOptions { SizeLimit = MaxEntries });

    public ICacheEntry CreateEntry(object key) => new SizedEntry(inner.CreateEntry(key));

    public bool TryGetValue(object key, out object? value) => inner.TryGetValue(key, out value);

    public void Remove(object key) => inner.Remove(key);

    public void Dispose() => inner.Dispose();

    private sealed class SizedEntry(ICacheEntry entry) : ICacheEntry
    {
        public object Key => entry.Key;

        public object? Value
        {
            get => entry.Value;
            set => entry.Value = value;
        }

        public DateTimeOffset? AbsoluteExpiration
        {
            get => entry.AbsoluteExpiration;
            set => entry.AbsoluteExpiration = value;
        }

        public TimeSpan? AbsoluteExpirationRelativeToNow
        {
            get => entry.AbsoluteExpirationRelativeToNow;
            set => entry.AbsoluteExpirationRelativeToNow = value;
        }

        public TimeSpan? SlidingExpiration
        {
            get => entry.SlidingExpiration;
            set => entry.SlidingExpiration = value;
        }

        public IList<IChangeToken> ExpirationTokens => entry.ExpirationTokens;

        public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks => entry.PostEvictionCallbacks;

        public CacheItemPriority Priority
        {
            get => entry.Priority;
            set => entry.Priority = value;
        }

        public long? Size
        {
            get => entry.Size;
            set => entry.Size = value;
        }

        public void Dispose()
        {
            entry.Size = Math.Max(entry.Size ?? 1, 1);
            entry.Dispose();
        }
    }
}
