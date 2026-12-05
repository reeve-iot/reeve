using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;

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
        string? version = null) =>
        new(
            descriptor.PluginTypeId,
            version,
            assemblyPath,
            PluginDeclarations.Of(descriptor),
            Hashes,
            replicas,
            calls,
            bindings,
            timeProvider,
            egress,
            loggerFactory,
            contractBound,
            budgets,
            handles,
            cacheMaxEntries);

    public static PooledPluginFactories FactoriesOver(
        IPoolReplicas replicas, PoolCalls calls, PooledBindings bindings, TimeProvider timeProvider, PluginsOptions? options = null) =>
        new(
            Hashes,
            replicas,
            calls,
            bindings,
            timeProvider,
            PooledEgressParts.WithoutGates,
            NullLoggerFactory.Instance,
            Options.Create(options ?? new PluginsOptions()),
            PooledTestBudgets.Defaults,
            new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance));

    public static PooledPluginTypes TypesOver(
        IPluginTypeDescriptorStore store,
        IPoolReplicas replicas,
        PoolCalls calls,
        PooledBindings bindings,
        TimeProvider timeProvider,
        PluginsOptions? options = null) =>
        new(store, Hashes, FactoriesOver(replicas, calls, bindings, timeProvider, options), replicas, calls, timeProvider);
}
