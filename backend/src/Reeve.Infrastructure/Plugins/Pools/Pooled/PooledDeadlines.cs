using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledDeadlines
{
    public static readonly TimeSpan Slack = TimeSpan.FromSeconds(10);

    public static TimeSpan Over(TimeSpan callerBound)
    {
        var padded = callerBound + Slack;
        return padded > PoolDeadlines.Call ? padded : PoolDeadlines.Call;
    }
}
