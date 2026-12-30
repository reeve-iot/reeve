using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed class GrainFunnel(GrainPoolCaller caller, Guid instanceId, long incarnation) : IPooledFunnel
{
    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        string owner,
        PoolCallClass callClass,
        CancellationToken cancellationToken) =>
        caller.CallAsync(
            target,
            request,
            requestInfo,
            responseInfo,
            new PoolCallOptions(deadline, Owner: owner, Class: callClass, Route: new PoolRoute.Instance(instanceId), DeadlineFromSend: callClass is PoolCallClass.Urgent),
            cancellationToken);

    public Task<TResponse> CallThisIncarnationAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        string owner,
        PoolCallClass callClass,
        CancellationToken cancellationToken) =>
        caller.CallAsync(
            target,
            request,
            requestInfo,
            responseInfo,
            new PoolCallOptions(deadline, Owner: owner, Class: callClass, Route: new PoolRoute.Instance(instanceId, Incarnation: incarnation)),
            cancellationToken);
}

internal sealed class GrainPooledInstance : PooledInstance
{
    private readonly PooledExposure exposure;
    private readonly IPooledFunnel funnel;
    private readonly string? loadedSha;
    private readonly PooledHealth health;
    private readonly IDisposable viewers;
    private volatile bool reachable = true;

    public GrainPooledInstance(
        Guid instanceId,
        string pluginTypeId,
        string poolId,
        IPoolAssignments assignments,
        PoolFailures failures,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        TimeSpan contractBound,
        PooledCallBudgets budgets,
        TimeSpan menuInterval,
        InstanceState.Running running,
        GrainPoolCaller caller,
        Func<GrainPooledInstance, ICameraWebRtcSource> webRtc,
        IDisposable viewers)
        : base(
            instanceId,
            pluginTypeId,
            assignments,
            failures,
            timeProvider,
            loggerFactory,
            contractBound,
            budgets,
            new RemoteMenu(HasMenu(running.Contracts), menuInterval))
    {
        this.poolId = poolId;
        this.viewers = viewers;
        Incarnation = running.Incarnation;
        loadedSha = running.LoadedBuild.AssemblySha256;
        funnel = new GrainFunnel(caller, instanceId, running.Incarnation);
        health = new PooledHealth(ReadHealthAsync, () => failures.PoolNotRunningText(poolId, pluginTypeId), timeProvider);
        health.Prime(ReportOf(running.Health));
        var facts = JsonSerializer.Deserialize(running.Facts.Span, PoolPluginJson.Default.InstanceFacts)
            ?? throw new InvalidOperationException("The observed facts of a running instance are empty.");
        var contracts = running.Contracts.ToHashSet(StringComparer.Ordinal);
        exposure = PooledExposure.Build(this, new InstanceCapabilities([.. contracts], facts), contracts, () => webRtc(this));
    }

    public long Incarnation { get; }

    public string? LoadedSha => loadedSha;

    public override PoolReplicaId? BoundReplica => null;

    protected override PooledExposure? Exposure => exposure;

    protected override IPooledFunnel Funnel => funnel;

    public bool Reachable => reachable;

    internal Task HealthSettled => health.Settled;

    public void Observe(InstanceHealth observed) => health.Offer(ReportOf(observed));

    public void Reach(bool connected) => reachable = connected;

    public void Retire() => viewers.Dispose();

    public override Task StartAsync(CancellationToken cancellationToken) => throw NoLifecycle();

    public override Task StopAsync(CancellationToken cancellationToken) => throw NoLifecycle();

    public override ValueTask DisposeAsync() => throw NoLifecycle();

    public override PluginHealthReport GetHealth() =>
        reachable
            ? health.Read()
            : new PluginHealthReport(PluginHealthStatus.Unknown, PooledProxies.PoolUnreachable, timeProvider.GetUtcNow());

    private Task<PluginHealthReport> ReadHealthAsync() =>
        funnel.CallAsync(
            LifecycleTargets.Health,
            new InstanceRef(InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.PluginHealthReport,
            PoolDeadlines.Health,
            PoolOwners.Instance(InstanceId),
            PoolCallClass.Urgent,
            CancellationToken.None);

    private static PluginHealthReport ReportOf(InstanceHealth observed) =>
        new(HealthOf(observed.Status), observed.Message, observed.CheckedAtUtc);

    private static PluginHealthStatus HealthOf(InstanceHealthStatus status) => status switch
    {
        InstanceHealthStatus.Unknown => PluginHealthStatus.Unknown,
        InstanceHealthStatus.Healthy => PluginHealthStatus.Healthy,
        InstanceHealthStatus.Degraded => PluginHealthStatus.Degraded,
        InstanceHealthStatus.Unhealthy => PluginHealthStatus.Unhealthy,
        InstanceHealthStatus.Faulted => PluginHealthStatus.Faulted,
        InstanceHealthStatus.NotConfigured => PluginHealthStatus.NotConfigured,
        _ => throw new InvalidOperationException($"The instance health status {status} is not a known case."),
    };

    private InvalidOperationException NoLifecycle() =>
        new($"The plugin instance {InstanceId} is a proxy of an instance its pool supervisor runs, and has no local lifecycle.");

    private static bool HasMenu(IReadOnlyList<string> contracts) =>
        contracts.Contains(InstanceContracts.Views) || contracts.Contains(InstanceContracts.Navigation) || contracts.Contains(InstanceContracts.Actions);
}
