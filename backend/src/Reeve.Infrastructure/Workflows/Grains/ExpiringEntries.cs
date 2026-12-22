using System.Diagnostics.CodeAnalysis;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class ExpiringEntries<TKey, TValue>(TimeProvider time)
    where TKey : notnull
{
    private readonly Dictionary<TKey, Entry> entries = [];

    public void Set(TKey key, TValue value, TimeSpan lifetime)
    {
        DropExpired();
        entries[key] = new Entry(value, time.GetTimestamp(), lifetime);
    }

    public void Remove(TKey key) => entries.Remove(key);

    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        DropExpired();
        var found = entries.TryGetValue(key, out var entry);
        value = found ? entry.Value : default;
        return found;
    }

    private void DropExpired()
    {
        foreach (var (key, entry) in entries)
        {
            if (time.GetElapsedTime(entry.Since) >= entry.Lifetime)
            {
                entries.Remove(key);
            }
        }
    }

    private readonly record struct Entry(TValue Value, long Since, TimeSpan Lifetime);
}
