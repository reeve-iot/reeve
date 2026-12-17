using Orleans;

namespace Reeve.PluginHost.Lifecycle;

[GenerateSerializer, Alias("reeve.pool.InstanceDrainState")]
internal sealed class InstanceDrainState
{
    [Id(0)]
    public byte[]? Bytes { get; set; }
}
