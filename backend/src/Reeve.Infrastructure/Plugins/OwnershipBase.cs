using System.Collections.Frozen;
using System.Collections.Immutable;
using Reeve.Infrastructure.Devices.Reconciling;

namespace Reeve.Infrastructure.Plugins;

internal sealed record OwnedSource(Guid PluginInstanceId, string ExternalId, Guid LogicalDeviceId, string DeviceType, int Priority)
{
    internal SourceKey Key => new(PluginInstanceId, ExternalId);
    internal OwnedDevice ToOwned() => new(PluginInstanceId, LogicalDeviceId, DeviceType);

    internal static int Compare(OwnedSource left, OwnedSource right)
    {
        var byPriority = left.Priority.CompareTo(right.Priority);
        if (byPriority != 0) return byPriority;
        var byInstance = left.PluginInstanceId.CompareTo(right.PluginInstanceId);
        return byInstance != 0 ? byInstance : string.CompareOrdinal(left.ExternalId, right.ExternalId);
    }
}

internal readonly record struct SourceKey(Guid PluginInstanceId, string ExternalId);

internal sealed class OwnershipBase
{
    internal static readonly OwnershipBase Empty = new(
        FrozenDictionary<SourceKey, OwnedSource>.Empty,
        FrozenDictionary<Guid, ImmutableArray<OwnedSource>>.Empty);

    private OwnershipBase(
        FrozenDictionary<SourceKey, OwnedSource> forward,
        FrozenDictionary<Guid, ImmutableArray<OwnedSource>> byLogical)
    {
        Forward = forward;
        ByLogical = byLogical;
    }

    internal FrozenDictionary<SourceKey, OwnedSource> Forward { get; }

    internal FrozenDictionary<Guid, ImmutableArray<OwnedSource>> ByLogical { get; }

    internal static OwnershipBase From(IEnumerable<DeviceRecord> devices)
    {
        var forward = new Dictionary<SourceKey, OwnedSource>();
        var byLogical = new Dictionary<Guid, ImmutableArray<OwnedSource>>();
        foreach (var device in devices)
        {
            var sources = new List<OwnedSource>(device.Sources.Length);
            foreach (var source in device.Sources)
            {
                var owned = new OwnedSource(source.PluginInstanceId, source.ExternalId, device.Id, source.DeviceType, source.Priority);
                if (!forward.TryAdd(owned.Key, owned))
                {
                    throw new InvalidOperationException(
                        $"device state: source {source.PluginInstanceId}/{source.ExternalId} is under devices {forward[owned.Key].LogicalDeviceId} and {device.Id}");
                }
                sources.Add(owned);
            }
            if (sources.Count == 0) continue;
            sources.Sort(OwnedSource.Compare);
            byLogical[device.Id] = [.. sources];
        }
        return new OwnershipBase(forward.ToFrozenDictionary(), byLogical.ToFrozenDictionary());
    }
}
