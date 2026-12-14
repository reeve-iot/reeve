using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal static class PoolHostBounds
{
    public static readonly TimeSpan InstanceSweep = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan Convergence = PoolDeadlines.Call;

    public static readonly TimeSpan Rest = PoolDeadlines.Call;

    public static readonly TimeSpan Assign = PoolForwardBudget.Assign + Rest;

    public static readonly TimeSpan Registered = PoolDeadlines.Call;

    public static readonly TimeSpan HostStop = PoolDeadlines.SessionEndExit + PoolDeadlines.Teardown;

    public static readonly TimeSpan Admission = PoolHandshake.Timeout + ReconnectBackoff.DefaultMaxDelay;

    public static readonly TimeSpan PoolStart = InstanceSweep + PoolDeadlines.Call;

    public static readonly TimeSpan Settled = Registered;

    public static TimeSpan StatusView(IServiceProvider host) =>
        2 * host.GetRequiredService<IOptions<ClusterOptions>>().Value.StatusReportInterval + Convergence;

    public static TimeSpan SessionGrace(IServiceProvider host) =>
        host.GetRequiredService<IOptions<PluginPoolsOptions>>().Value.SessionGrace();

    public static TimeSpan PoolLossRecorded(IServiceProvider host) => SessionGrace(host) + PoolStart;

    public static TimeSpan AdmissionAfterLoss(IServiceProvider host) => SessionGrace(host) + Admission;

    public static TimeSpan AdmissionAfterStop(IServiceProvider host) =>
        host.GetRequiredService<PoolHostSlots>().TimeToLive + Admission;
}
