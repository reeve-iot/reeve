using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.PluginHost.Protocol;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal static class PoolHostBounds
{
    public static readonly TimeSpan InstanceSweep = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan Convergence = PoolDeadlines.Call;

    public static readonly TimeSpan Rest = PoolDeadlines.Call;

    public static readonly TimeSpan Assign = PoolDeadlines.Call + Rest;

    public static readonly TimeSpan Registered = PoolDeadlines.Call;

    public static readonly TimeSpan HostStop = PoolDeadlines.ExitBound + PoolDeadlines.Teardown;

    public static readonly TimeSpan Admission = PoolDeadlines.Call + TimeSpan.FromSeconds(30);

    public static readonly TimeSpan PoolStart = InstanceSweep + PoolDeadlines.Call;

    public static readonly TimeSpan Settled = Registered;

    public static TimeSpan StatusView(IServiceProvider host) =>
        2 * host.GetRequiredService<IOptions<ClusterOptions>>().Value.StatusReportInterval + Convergence;
}
