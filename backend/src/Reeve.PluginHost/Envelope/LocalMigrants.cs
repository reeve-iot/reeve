using System.Collections.Concurrent;
using Orleans.Runtime;

namespace Reeve.PluginHost.Envelope;

internal sealed class LocalMigrants
{
    private readonly ConcurrentDictionary<GrainId, byte> grains = new();

    public void Add(GrainId id) => grains[id] = 0;

    public void Remove(GrainId id) => grains.TryRemove(id, out _);

    public IReadOnlyList<GrainId> Snapshot() => [.. grains.Keys];
}
