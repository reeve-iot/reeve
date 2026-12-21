using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.HostCall")]
public sealed record HostCall(
    [property: Id(0)] Guid? Binding,
    [property: Id(1)] string Target,
    [property: Id(2)] ReadOnlyMemory<byte> Payload,
    [property: Id(3)] TimeSpan? Deadline,
    [property: Id(4)] string? Home,
    [property: Id(5)] string? Caller = null);
