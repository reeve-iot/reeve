using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.DeviceFeeds")]
public sealed record DeviceFeeds(
    [property: Id(0)] bool State,
    [property: Id(1)] bool Typed,
    [property: Id(2)] bool AllTypes,
    [property: Id(3)] IReadOnlyList<string> Types);
