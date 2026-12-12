using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledRemotePlugin : PooledInstance
{
    private readonly PooledExposure exposure;
    private readonly PoolForwardFunnel funnel;

    public PooledRemotePlugin(
        RemoteEntry entry,
        IPoolForward forward,
        Action<RemoteKey> forget,
        TimeSpan menuInterval,
        IPoolAssignments assignments,
        PoolCalls calls,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        TimeSpan contractBound,
        PooledCallBudgets budgets,
        PooledHandles handles)
        : base(
            entry.InstanceId,
            entry.PluginTypeId,
            assignments,
            calls,
            timeProvider,
            loggerFactory,
            contractBound,
            budgets,
            new RemoteMenu(HasMenu(entry.Contracts), menuInterval))
    {
        Key = entry.Key;
        poolId = entry.PoolId;
        funnel = new PoolForwardFunnel(forward, entry, forget);
        exposure = PooledExposure.BuildRemote(
            this,
            entry.Contracts,
            new InstanceFacts(entry.DiscoveryProviderType, entry.OnboardingKind, entry.OnboardingDisplayName, null, null, entry.PluginVersion),
            handles,
            loggerFactory);
    }

    public RemoteKey Key { get; }

    public override PoolReplicaId? BoundReplica => null;

    protected override PooledExposure? Exposure => exposure;

    protected override IPooledFunnel Funnel => funnel;

    public override Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public override PluginHealthReport GetHealth() =>
        new(PluginHealthStatus.Unknown, "The instance runs in a pool that another replica hosts.", timeProvider.GetUtcNow());

    private static bool HasMenu(IReadOnlySet<string> contracts) =>
        contracts.Contains(InstanceContracts.Views) || contracts.Contains(InstanceContracts.Navigation) || contracts.Contains(InstanceContracts.Actions);
}
