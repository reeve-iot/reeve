using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Repositories;

public sealed class OciRegistryTokenCache(ISystemClock clock)
{
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan RenewalMargin = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromSeconds(60);

    private const int MaxEntries = 512;

    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    private readonly record struct Entry(string Token, DateTimeOffset ExpiresAtUtc);

    public string? TryGet(string key)
    {
        if (!entries.TryGetValue(key, out var entry)) return null;
        if (clock.UtcNow >= entry.ExpiresAtUtc)
        {
            entries.TryRemove(key, out _);
            return null;
        }
        return entry.Token;
    }

    public void Set(string key, string token, TimeSpan lifetime)
    {
        if (string.IsNullOrWhiteSpace(token)) return;

        var effective = lifetime - RenewalMargin;
        if (effective > MaxLifetime) effective = MaxLifetime;
        if (effective <= TimeSpan.Zero) return;

        if (entries.Count >= MaxEntries) Prune();
        entries[key] = new Entry(token, clock.UtcNow + effective);
    }

    public void Invalidate(string key) => entries.TryRemove(key, out _);

    private void Prune()
    {
        var now = clock.UtcNow;
        foreach (var pair in entries)
        {
            if (now >= pair.Value.ExpiresAtUtc) entries.TryRemove(pair.Key, out _);
        }
        if (entries.Count >= MaxEntries) entries.Clear();
    }

    public static string KeyFor(string registry, string repository, string? credential)
        => $"{registry}\n{repository}\n{Fingerprint(credential)}";

    private static string Fingerprint(string? credential)
        => string.IsNullOrEmpty(credential)
            ? "anonymous"
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential)))[..16];
}
