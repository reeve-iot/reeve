namespace Reeve.PluginAbstractions;

/// <summary>Per-instance namespaced distributed cache with TTL, keys prefixed by the host. DISTINCT from the
/// in-process <see cref="IPluginHostServices.Cache"/>: it survives a restart and is shared across replicas.</summary>
public interface IPluginDistributedCache
{
    /// <summary>The value for <paramref name="key"/> in this instance's namespace, or null when
    /// absent/expired.</summary>
    Task<string?> GetAsync(string key, CancellationToken ct);

    /// <summary>Store <paramref name="value"/> under <paramref name="key"/> with an optional TTL. Every entry expires:
    /// a null, zero or negative TTL means the 30-day maximum, and a longer TTL is lowered to it.</summary>
    Task SetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct);

    /// <summary>Atomic get-and-delete in one round-trip: returns the current value (or null) and
    /// removes the key. Delivery is at most once: the cache client takes no cancellation, so a call
    /// the caller abandons (a deadline, a cancelled token) can still delete the value without the
    /// caller ever receiving it.</summary>
    Task<string?> GetDeleteAsync(string key, CancellationToken ct);

    /// <summary>Store <paramref name="value"/> only if <paramref name="key"/> is absent, decided in one
    /// atomic round-trip; true when this caller wrote it. TTL behaves as on <see cref="SetAsync"/>.</summary>
    Task<bool> TrySetAsync(string key, string value, TimeSpan? ttl, CancellationToken ct);

    /// <summary>Remove <paramref name="key"/> from this instance's namespace (no-op if absent).</summary>
    Task RemoveAsync(string key, CancellationToken ct);
}
