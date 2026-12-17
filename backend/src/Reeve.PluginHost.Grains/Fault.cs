using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.Fault")]
public sealed record Fault(
    [property: Id(0)] string Code,
    [property: Id(1)] string Message,
    [property: Id(2)] IReadOnlyDictionary<string, string> Data);
