using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

public abstract record PooledStart
{
    private PooledStart()
    {
    }

    public sealed record Running : PooledStart;

    public sealed record Failed(Fault Fault) : PooledStart;

    public sealed record Unconfirmed : PooledStart;
}
