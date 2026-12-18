using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPluginFactory(
    string pluginTypeId,
    string? version,
    string assemblyPath,
    PluginDeclaration declared,
    IPooledTypeVerification verification,
    PluginAssemblyHashes hashes,
    IPoolFileOffers offers,
    IPoolReplicas replicas,
    IPoolAssignments assignments,
    PoolCalls calls,
    PooledBindings bindings,
    TimeProvider timeProvider,
    PoolEgressAccess egress,
    ILoggerFactory loggerFactory,
    TimeSpan contractBound,
    PooledCallBudgets budgets,
    PooledHandles handles,
    int cacheMaxEntries,
    string backendReplicaId) : IPluginFactory, IPluginCapabilitySource
{
    private readonly PluginFactoryDescriptor factory = declared.Factory
        ?? throw new ArgumentException("A pooled plugin factory needs a declared factory.", nameof(declared));

    public string PluginTypeId => pluginTypeId;

    public string AssemblyPath => assemblyPath;

    public string? Version => version;

    public PluginDeclaration Declared => declared;

    public string DisplayName => factory.DisplayName;

    public string Description => factory.Description;

    public PluginCategory Category => factory.Category;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => factory.ConfigurationSchema;

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers => factory.DiscoveryMatchers;

    public IReadOnlyList<string> RequestedPermissions => factory.RequestedPermissions;

    public IReadOnlyList<string> RequestedDeviceTypes => factory.RequestedDeviceTypes;

    public IReadOnlyList<string> RequestedHosts => factory.RequestedHosts;

    public bool SupportsConfigFlow => factory.SupportsConfigFlow;

    internal PoolFailures Failures => calls.Failures;

    internal string? AssignedPool => assignments.PoolOf(pluginTypeId);

    internal Task<bool> WouldRefuseForMissingProxyAddressAsync(string poolId, CancellationToken cancellationToken) =>
        egress.WouldRefuseStartAsync(this, poolId, cancellationToken);

    internal PooledScopeRequest ScopeRequest(Guid subjectId, IPluginHostServices hostServices) =>
        new(pluginTypeId, assemblyPath, subjectId, hostServices, declared, version);

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new PooledPlugin(instanceId, pluginTypeId, assemblyPath, version, declared, verification, hashes, offers, config, host, replicas, assignments, calls, bindings, timeProvider, egress, loggerFactory, contractBound, budgets, handles, cacheMaxEntries);

    internal async Task<AssembledSpec> AssembleSpecAsync(
        Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host, PoolReplicaId replicaId, string assemblySha256, CancellationToken cancellationToken)
    {
        var poolId = assignments.PoolOf(pluginTypeId) ?? throw PooledCallFailures.TypeUnplaced(pluginTypeId);
        var offer = await offers.ForAsync(replicaId, poolId, pluginTypeId, assemblyPath, cancellationToken).ConfigureAwait(false);
        var bound = new PooledBinding(PooledBindingKind.Instance, pluginTypeId, instanceId, replicaId, host);
        var settings = PooledSpecs.Bind(egress, bindings, bound, poolId, static () => { });
        return new AssembledSpec(bound, PooledSpecs.Request(instanceId, bound, config, pluginTypeId, offer, assemblySha256, host, settings, cacheMaxEntries));
    }

    internal async Task<PooledTypeSource> SourceAsync(CancellationToken cancellationToken) =>
        new(pluginTypeId, version, assemblyPath, await hashes.OfAsync(assemblyPath, cancellationToken).ConfigureAwait(false), declared);

    internal GrainPooledInstance CreateProxy(
        string poolId, Guid instanceId, InstanceState.Running running, GrainPoolCaller caller, TimeSpan menuInterval) =>
        new(
            instanceId, pluginTypeId, poolId, assignments, calls, timeProvider, loggerFactory, contractBound, budgets, menuInterval, running, caller,
            owner => new PooledWebRtcSource(
                owner,
                new GrainViewerSeats(
                    bindings, pluginTypeId, instanceId, PoolHostObservers.IdOf(backendReplicaId, poolId), backendReplicaId, PooledWebRtcSource.MaxSessionsPerInstance),
                handles,
                loggerFactory));

    internal PooledRemotePlugin CreateRemote(
        RemoteEntry entry, IPoolForward forward, Action<RemoteKey> forget, TimeSpan menuInterval, PoolCallbackSessions callbacks) =>
        new(entry, forward, forget, menuInterval, assignments, calls, timeProvider, loggerFactory, contractBound, budgets, callbacks);

    internal async Task VerifyAsync(CancellationToken cancellationToken) =>
        await PooledPlugin.VerifyTypeAsync(
            replicas, verification, hashes, pluginTypeId, assignments.PoolOf(pluginTypeId), version, assemblyPath, declared, cancellationToken).ConfigureAwait(false);

    internal async Task VerifyInAsync(PoolReplica replica, CancellationToken cancellationToken) =>
        await PooledPlugin.VerifyTypeInAsync(
            replica, verification, hashes, pluginTypeId, version, assemblyPath, declared, cancellationToken).ConfigureAwait(false);

    public T? TryGetCapability<T>()
        where T : class => null;
}

internal readonly record struct AssembledSpec(PooledBinding Binding, Reeve.PluginHost.Protocol.Plugins.CreateInstanceRequest Request);
