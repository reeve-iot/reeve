using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable]
public sealed record InstanceBuild(
    [property: Id(0)] string PluginTypeId,
    [property: Id(1)] string AssemblySha256,
    [property: Id(2)] string? FilesDigest,
    [property: Id(3)] long ConfigurationVersion);
