using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.TypeDescribe")]
public sealed record TypeDescribe(
    [property: Id(0)] string PluginTypeId,
    [property: Id(1)] string EntryPath,
    [property: Id(2)] string FilesDigest,
    [property: Id(3)] string HomeReplicaId);
