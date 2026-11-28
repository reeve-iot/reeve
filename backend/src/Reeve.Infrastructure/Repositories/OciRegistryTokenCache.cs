using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Reeve.Application.Abstractions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Repositories;

public sealed class OciRegistryTokenCache(ISystemClock clock)
{
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan RenewalMargin = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromSeconds(60);

    private const int MaxEntries = 512;

    [SingleNodeState("Per-process cache of short-lived registry bearer tokens (<=10 min, self-expiring, self-pruning). Nothing coordinates on it: a replica with a cold cache simply performs the token exchange it would have performed anyway, so replicas need not converge — the only cost of a miss is the latency this cache exists to avoid. Propagating it would be a SECURITY REGRESSION: it would put live bearer tokens on the cluster bus / in Redis, widening the blast radius of exactly the secrets KeyFor() already fingerprints to keep out of the dictionary keys.")]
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
