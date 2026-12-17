using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable]
public sealed record ScopeOpen(
    [property: Id(0)] Guid Binding,
    [property: Id(1)] ScopeKind Kind);
