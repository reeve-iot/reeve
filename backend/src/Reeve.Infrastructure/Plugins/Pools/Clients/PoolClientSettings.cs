using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed record PoolClientSettings(string ExpectedBuild, TimeSpan RetryDelay, TimeSpan GatewayRefresh, TimeSpan StopBudget)
{
    public static PoolClientSettings Default { get; } = new(PoolBuild.Current, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));
}
