using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPluginFactory(
    PluginTypeDescriptor descriptor,
    string assemblyPath,
    string assemblySha256,
    IPoolReplicas replicas,
    PoolCalls calls,
    PooledBindings bindings,
    TimeProvider timeProvider,
    PoolEgressAccess egress,
    ILoggerFactory loggerFactory,
    TimeSpan contractBound,
    PooledCallBudgets budgets,
    PooledHandles handles,
    int cacheMaxEntries) : IPluginFactory, IPluginCapabilitySource
{
    private readonly PluginFactoryDescriptor factory = descriptor.Factory
        ?? throw new PooledPluginCallException(
            PluginCallCodes.TypeNotFound,
            PoolCallLimits.CutMessage($"The pool described '{PoolCallLimits.CutMessage(descriptor.PluginTypeId)}' as a type without a plugin factory.")!);

    public string PluginTypeId => descriptor.PluginTypeId;

    public string DisplayName => factory.DisplayName;

    public string Description => factory.Description;

    public PluginCategory Category => factory.Category;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => factory.ConfigurationSchema;

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers => factory.DiscoveryMatchers;

    public IReadOnlyList<string> RequestedPermissions => factory.RequestedPermissions;

    public IReadOnlyList<string> RequestedDeviceTypes => factory.RequestedDeviceTypes;

    public IReadOnlyList<string> RequestedHosts => factory.RequestedHosts;

    public string? DeploymentManifestJson => factory.DeploymentManifestJson;

    public bool IsSystem => factory.IsSystem;

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new PooledPlugin(instanceId, descriptor.PluginTypeId, assemblyPath, assemblySha256, config, host, replicas, calls, bindings, timeProvider, egress, loggerFactory, contractBound, budgets, handles, cacheMaxEntries);

    public T? TryGetCapability<T>()
        where T : class => null;
}
