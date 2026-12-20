using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed record PoolClientSettings(string ExpectedBuild, TimeSpan RetryDelay, TimeSpan MaxRetryDelay, TimeSpan GatewayRefresh, TimeSpan ResponseTimeout, TimeSpan StopBudget, TimeSpan RenewBefore)
{
    private const int MaxDoublings = 16;

    public static PoolClientSettings Default { get; } = new(
        PoolBuild.Current,
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromDays(30));

    public TimeSpan RetryDelayFor(int attempt)
    {
        var doubled = RetryDelay * Math.Pow(2, Math.Min(attempt, MaxDoublings));
        return doubled < MaxRetryDelay ? doubled : MaxRetryDelay;
    }
}
