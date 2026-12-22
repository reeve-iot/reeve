using System.Collections.Concurrent;
using Orleans.Runtime;

namespace Reeve.PluginHost.Envelope;

internal sealed class LocalMigrants
{
    private readonly ConcurrentDictionary<GrainId, IGrainContext> grains = new();

    public void Add(IGrainContext context) => grains[context.GrainId] = context;

    public void Remove(GrainId id) => grains.TryRemove(id, out _);

    public IReadOnlyList<IGrainContext> Snapshot() => [.. grains.Values];
}
