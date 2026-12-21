using Orleans;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public abstract record PoolClientResult
{
    private PoolClientResult()
    {
    }

    public sealed record Connected(IClusterClient Client, CancellationToken Lost = default) : PoolClientResult
    {
        public PoolBuildSpread Builds { get; init; } = new PoolBuildSpread.Uniform();
    }

    public sealed record NotConnected(string Reason) : PoolClientResult;

    public sealed record Unknown : PoolClientResult;
}
