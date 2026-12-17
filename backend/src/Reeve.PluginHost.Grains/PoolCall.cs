using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable]
public sealed record PoolCall(
    [property: Id(0)] string Target,
    [property: Id(1)] ReadOnlyMemory<byte> Payload,
    [property: Id(2)] Guid? Binding,
    [property: Id(3)] TimeSpan? Deadline);
