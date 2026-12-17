using Orleans;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public abstract record PoolClientResult
{
    private PoolClientResult()
    {
    }

    public sealed record Connected(IClusterClient Client, CancellationToken Lost = default) : PoolClientResult;

    public sealed record NotConnected(string Reason) : PoolClientResult;

    public sealed record BuildMismatch(string Expected, string Actual) : PoolClientResult;

    public sealed record Unknown : PoolClientResult;
}
