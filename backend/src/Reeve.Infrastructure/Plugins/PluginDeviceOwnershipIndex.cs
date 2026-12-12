using System.Collections.Immutable;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginDeviceOwnershipIndex : IPluginDeviceOwnershipIndex
{
    private sealed record OverlayEntry(long Stamp, OwnedSource? Value);

    private sealed record View(OwnershipBase Base, ImmutableDictionary<SourceKey, OverlayEntry> Overlay);

    private View view = new(OwnershipBase.Empty, ImmutableDictionary<SourceKey, OverlayEntry>.Empty);
    private readonly System.Threading.Lock gate = new();
    private long stamp;

    internal long Stamp => Interlocked.Read(ref stamp);

    public bool TryGet(Guid pluginInstanceId, string externalId, out OwnedDevice owned)
    {
        var key = KeyOf(pluginInstanceId, externalId);
        if (key is { } found && Effective(Volatile.Read(ref view), found) is { } source)
        {
            owned = source.ToOwned();
            return true;
        }
        owned = default;
        return false;
    }

    public bool TryGetByLogicalId(Guid logicalDeviceId, out OwnedDevice owned) =>
        Best(logicalDeviceId, null, out owned);

    public bool TryGetSource(Guid logicalDeviceId, string externalId, out OwnedDevice owned)
    {
        var trimmed = externalId?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            owned = default;
            return false;
        }
        return Best(logicalDeviceId, trimmed, out owned);
    }

    public void Upsert(string externalId, OwnedDevice owned)
    {
        var key = KeyOf(owned.PluginInstanceId, externalId);
        if (key is not { } found) return;

        lock (gate)
        {
            var current = view;
            var effective = Effective(current, found);
            if (effective is not null && effective.LogicalDeviceId == owned.LogicalDeviceId && effective.DeviceType == owned.DeviceType) return;

            var priority = effective is not null && effective.LogicalDeviceId == owned.LogicalDeviceId ? effective.Priority : int.MaxValue;
            var source = new OwnedSource(found.PluginInstanceId, found.ExternalId, owned.LogicalDeviceId, owned.DeviceType, priority);
            Write(current, found, source);
        }
    }

    public void Remove(Guid pluginInstanceId, string externalId)
    {
        var key = KeyOf(pluginInstanceId, externalId);
        if (key is not { } found) return;

        lock (gate)
        {
            var current = view;
            if (Effective(current, found) is null) return;
            Write(current, found, null);
        }
    }

    internal void ReplaceAll(OwnershipBase next, long prunedThrough)
    {
        ArgumentNullException.ThrowIfNull(next);
        lock (gate)
        {
            var current = view;
            var stale = current.Overlay.Where(pair => pair.Value.Stamp <= prunedThrough).Select(pair => pair.Key).ToArray();
            Volatile.Write(ref view, new View(next, stale.Length == 0 ? current.Overlay : current.Overlay.RemoveRange(stale)));
        }
    }

    private void Write(View current, SourceKey key, OwnedSource? value)
    {
        var written = Interlocked.Increment(ref stamp);
        Volatile.Write(ref view, current with { Overlay = current.Overlay.SetItem(key, new OverlayEntry(written, value)) });
    }

    private static SourceKey? KeyOf(Guid pluginInstanceId, string externalId)
    {
        var trimmed = externalId?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : new SourceKey(pluginInstanceId, trimmed);
    }

    private static OwnedSource? Effective(View snapshot, SourceKey key) =>
        snapshot.Overlay.TryGetValue(key, out var entry)
            ? entry.Value
            : snapshot.Base.Forward.GetValueOrDefault(key);

    private static bool MatchesExternalId(OwnedSource source, string? externalId) =>
        externalId is null || string.Equals(source.ExternalId, externalId, StringComparison.Ordinal);

    private static OwnedSource? FirstBaseCandidate(View snapshot, Guid logicalDeviceId, string? externalId)
    {
        if (snapshot.Base.ByLogical.TryGetValue(logicalDeviceId, out var sources))
        {
            foreach (var source in sources)
            {
                if (!MatchesExternalId(source, externalId)) continue;
                if (snapshot.Overlay.ContainsKey(source.Key)) continue;
                return source;
            }
        }
        return null;
    }

    private static OwnedSource? BestOverlayCandidate(View snapshot, Guid logicalDeviceId, string? externalId, OwnedSource? best)
    {
        foreach (var entry in snapshot.Overlay)
        {
            var source = entry.Value.Value;
            if (source is null || source.LogicalDeviceId != logicalDeviceId) continue;
            if (!MatchesExternalId(source, externalId)) continue;
            if (best is null || OwnedSource.Compare(source, best) < 0) best = source;
        }
        return best;
    }

    private bool Best(Guid logicalDeviceId, string? externalId, out OwnedDevice owned)
    {
        var snapshot = Volatile.Read(ref view);
        var best = FirstBaseCandidate(snapshot, logicalDeviceId, externalId);
        if (!snapshot.Overlay.IsEmpty)
        {
            best = BestOverlayCandidate(snapshot, logicalDeviceId, externalId, best);
        }
        if (best is null)
        {
            owned = default;
            return false;
        }
        owned = best.ToOwned();
        return true;
    }
}
