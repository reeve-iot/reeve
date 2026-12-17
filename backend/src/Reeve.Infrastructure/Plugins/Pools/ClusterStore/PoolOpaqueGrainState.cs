using System.Diagnostics.CodeAnalysis;
using Orleans;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public sealed class PoolOpaqueState
{
    public byte[] Payload { get; set; } = [];
}

internal sealed class PoolOpaqueGrainState : IGrainState<PoolOpaqueState>
{
    [AllowNull]
    public PoolOpaqueState State { get; set; } = new();

    public string? ETag { get; set; }

    public bool RecordExists { get; set; }
}
