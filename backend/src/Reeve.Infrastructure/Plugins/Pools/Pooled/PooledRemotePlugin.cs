using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledRemotePlugin : PooledInstance
{
    private readonly PooledExposure exposure;
    private readonly PoolForwardFunnel funnel;
    private volatile RemoteBuild build = RemoteBuild.NotKnown;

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
        PoolCallbackSessions callbacks)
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
        ReadBuild(entry);
        poolId = entry.PoolId;
        funnel = new PoolForwardFunnel(forward, entry, forget);
        exposure = PooledExposure.BuildRemote(
            this,
            entry.Contracts,
            new InstanceFacts(entry.DiscoveryProviderType, entry.OnboardingKind, entry.OnboardingDisplayName, null, null, entry.PluginVersion),
            () => new RemoteWebRtcSource(this, entry, callbacks, loggerFactory));
    }

    public RemoteKey Key { get; }

    public (string? LoadedSha, string? PendingSha) Build => (build.LoadedSha, build.PendingSha);

    internal void ReadBuild(RemoteEntry entry)
    {
        build = new RemoteBuild(entry.LoadedSha, entry.PendingSha);
    }

    public override PoolReplicaId? BoundReplica => null;

    protected override PooledExposure? Exposure => exposure;

    protected override IPooledFunnel Funnel => funnel;

    public override Task StartAsync(CancellationToken cancellationToken) => throw NoLifecycle();

    public override Task StopAsync(CancellationToken cancellationToken) => throw NoLifecycle();

    public override ValueTask DisposeAsync() => throw NoLifecycle();

    public override PluginHealthReport GetHealth() =>
        new(PluginHealthStatus.Unknown, "The instance runs in a pool that another replica hosts.", timeProvider.GetUtcNow());

    private InvalidOperationException NoLifecycle() =>
        new($"The plugin instance {InstanceId} is a remote object of a pool another replica hosts, and has no local lifecycle.");

    private static bool HasMenu(IReadOnlySet<string> contracts) =>
        contracts.Contains(InstanceContracts.Views) || contracts.Contains(InstanceContracts.Navigation) || contracts.Contains(InstanceContracts.Actions);
}

internal sealed record RemoteBuild(string? LoadedSha, string? PendingSha)
{
    public static readonly RemoteBuild NotKnown = new(null, null);
}
