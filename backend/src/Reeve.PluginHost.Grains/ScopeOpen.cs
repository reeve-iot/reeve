using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.ScopeOpen")]
public sealed record ScopeOpen(
    [property: Id(0)] Guid Binding,
    [property: Id(1)] ScopeKind Kind,
    [property: Id(2)] string HomeReplicaId,
    [property: Id(3)] ReadOnlyMemory<byte> Opening,
    [property: Id(4)] Guid Subject,
    [property: Id(5)] bool Describe,
    [property: Id(6)] string HomeIncarnation = "");
