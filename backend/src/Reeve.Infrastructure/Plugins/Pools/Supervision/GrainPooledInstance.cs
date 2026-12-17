using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed class GrainFunnel(GrainPoolCaller caller, Guid instanceId) : IPooledFunnel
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
            new PoolCallOptions(deadline, Owner: owner, Class: callClass, Route: new PoolRoute.Instance(instanceId)),
            cancellationToken);
}

internal sealed class GrainPooledInstance : PooledInstance
{
    private readonly PooledExposure exposure;
    private readonly IPooledFunnel funnel;
    private readonly string? loadedSha;
    private volatile InstanceHealth health;
    private volatile bool reachable = true;

    public GrainPooledInstance(
        Guid instanceId,
        string pluginTypeId,
        string poolId,
        IPoolAssignments assignments,
        PoolCalls calls,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        TimeSpan contractBound,
        PooledCallBudgets budgets,
        TimeSpan menuInterval,
        InstanceState.Running running,
        GrainPoolCaller caller,
        Func<GrainPooledInstance, ICameraWebRtcSource> webRtc)
        : base(
            instanceId,
            pluginTypeId,
            assignments,
            calls,
            timeProvider,
            loggerFactory,
            contractBound,
            budgets,
            new RemoteMenu(HasMenu(running.Contracts), menuInterval))
    {
        this.poolId = poolId;
        Incarnation = running.Incarnation;
        loadedSha = running.LoadedBuild.AssemblySha256;
        health = running.Health;
        funnel = new GrainFunnel(caller, instanceId);
        var facts = JsonSerializer.Deserialize(running.Facts.Span, PoolPluginJson.Default.InstanceFacts)
            ?? throw new InvalidOperationException("The observed facts of a running instance are empty.");
        var contracts = running.Contracts.ToHashSet(StringComparer.Ordinal);
        exposure = PooledExposure.Build(this, new InstanceCapabilities([.. contracts], facts), contracts, () => webRtc(this), remote: true);
    }

    public long Incarnation { get; }

    public string? LoadedSha => loadedSha;

    public override PoolReplicaId? BoundReplica => null;

    protected override PooledExposure? Exposure => exposure;

    protected override IPooledFunnel Funnel => funnel;

    public bool Reachable => reachable;

    public void Observe(InstanceHealth observed) => health = observed;

    public void Reach(bool connected) => reachable = connected;

    public override Task StartAsync(CancellationToken cancellationToken) => throw NoLifecycle();

    public override Task StopAsync(CancellationToken cancellationToken) => throw NoLifecycle();

    public override ValueTask DisposeAsync() => throw NoLifecycle();

    public override PluginHealthReport GetHealth()
    {
        var observed = health;
        return !reachable
            ? new PluginHealthReport(PluginHealthStatus.Unknown, PooledProxies.PoolUnreachable, timeProvider.GetUtcNow())
            : new PluginHealthReport(HealthOf(observed.Status), observed.Message, observed.CheckedAtUtc);
    }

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
