using Reeve.PluginHost.Protocol;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal static class PoolHostBounds
{
    public static readonly TimeSpan StartOverrun = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan Convergence = PoolDeadlines.Call;

    public static readonly TimeSpan Rest = PoolDeadlines.Call;

    public static readonly TimeSpan Assign = PoolDeadlines.Call + Rest;

    public static readonly TimeSpan Registered = PoolDeadlines.Call;

    public static readonly TimeSpan HostStop = PoolDeadlines.ExitBound + PoolDeadlines.Teardown;

    public static readonly TimeSpan Admission = PoolDeadlines.Call + TimeSpan.FromSeconds(30);

    public static readonly TimeSpan PoolStart = StartOverrun + PoolDeadlines.Call;

    public static readonly TimeSpan Settled = Registered;
}
