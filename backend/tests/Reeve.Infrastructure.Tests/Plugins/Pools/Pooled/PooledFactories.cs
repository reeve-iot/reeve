using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal static class PooledFactories
{
    public static PluginAssemblyHashes Hashes { get; } = new(NullLogger<PluginAssemblyHashes>.Instance);

    public static PooledPluginFactory Of(
        PluginTypeDescriptor descriptor,
        string assemblyPath,
        IPoolReplicas replicas,
        PoolCalls calls,
        PooledBindings bindings,
        TimeProvider timeProvider,
        PoolEgressAccess egress,
        ILoggerFactory loggerFactory,
        TimeSpan contractBound,
        PooledCallBudgets budgets,
        PooledHandles handles,
        int cacheMaxEntries,
        string? version = null,
        IPoolAssignments? assignments = null,
        IPooledTypeVerification? verification = null,
        IPluginFileLists? lists = null)
    {
        Files.TypePaths.For(bindings).Add(descriptor.PluginTypeId, assemblyPath);
        return new(
            descriptor.PluginTypeId,
            version,
            assemblyPath,
            PluginDeclarations.Of(descriptor),
            verification ?? InertTypeVerification.Instance,
            Hashes,
            lists ?? InertFileLists.Instance,
            replicas,
            assignments ?? FixedPoolAssignments.Placing(descriptor.PluginTypeId),
            calls,
            bindings,
            timeProvider,
            egress,
            loggerFactory,
            contractBound,
            budgets,
            handles,
            cacheMaxEntries,
            new Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras.ViewerHomes(new Reeve.Infrastructure.Cluster.ReplicaIdentity("test-replica"), _ => true));
    }

    public static PooledPluginFactories FactoriesOver(
        IPoolReplicas replicas, PoolCalls calls, PooledBindings bindings, TimeProvider timeProvider, PluginsOptions? options = null,
        IPoolAssignments? assignments = null, IPooledTypeVerification? verification = null, IPluginFileLists? lists = null,
        PoolEgressAccess? egress = null) =>
        new(
            verification ?? InertTypeVerification.Instance,
            Hashes,
            lists ?? InertFileLists.Instance,
            replicas,
            assignments ?? FixedPoolAssignments.Placing(FixedPoolAssignments.FixtureTypeIds),
            calls,
            bindings,
            timeProvider,
            egress ?? PooledEgressParts.WithoutGates,
            NullLoggerFactory.Instance,
            Options.Create(options ?? new PluginsOptions()),
            PooledTestBudgets.Defaults,
            new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras.ViewerHomes(new Reeve.Infrastructure.Cluster.ReplicaIdentity("test-replica"), _ => true));

    public static PooledPluginTypes TypesOver(
        IPoolReplicas replicas,
        PoolCalls calls,
        PooledBindings bindings,
        TimeProvider timeProvider,
        PluginRegistry? registry = null,
        PluginsOptions? options = null,
        Microsoft.Extensions.DependencyInjection.IServiceScopeFactory? installRecords = null,
        IPoolAssignments? assignments = null,
        IPooledTypeVerification? verification = null,
        IPluginFileLists? lists = null,
        PoolEgressAccess? egress = null) =>
        new(
            registry ?? EmptyRegistry(timeProvider),
            NativeCatalogues.Over(options ?? new PluginsOptions(), installRecords ?? Reeve.Infrastructure.Tests.Plugins.EmptyInstallRecords.Scopes()),
            FactoriesOver(replicas, calls, bindings, timeProvider, options, assignments, verification, lists, egress));

    public static PluginDeclaration MinimalDeclaration { get; } = new(
        PluginDeclarationSchema.Current,
        new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [], [], [], true),
        new PluginPartsDescriptor([], [], []));

    public static PooledScopeRequest ScopeRequest(
        string pluginTypeId, string assemblyPath, Guid subjectId, IPluginHostServices host, string? version = null, PluginDeclaration? declaration = null) =>
        new(pluginTypeId, assemblyPath, subjectId, host, declaration ?? MinimalDeclaration, version);

    public static PluginRegistry EmptyRegistry(TimeProvider timeProvider) =>
        new(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));
}
