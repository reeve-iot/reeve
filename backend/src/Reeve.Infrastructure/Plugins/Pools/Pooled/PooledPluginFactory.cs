using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;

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
    PooledHandles handles) : IPluginFactory, IPluginCapabilitySource
{
    public string PluginTypeId => descriptor.PluginTypeId;

    public string DisplayName => descriptor.DisplayName;

    public string Description => descriptor.Description;

    public PluginCategory Category => descriptor.Category;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => descriptor.ConfigurationSchema;

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers => descriptor.DiscoveryMatchers;

    public IReadOnlyList<string> RequestedPermissions => descriptor.RequestedPermissions;

    public IReadOnlyList<string> RequestedDeviceTypes => descriptor.RequestedDeviceTypes;

    public IReadOnlyList<string> RequestedHosts => descriptor.RequestedHosts;

    public string? DeploymentManifestJson => descriptor.DeploymentManifestJson;

    public bool IsSystem => descriptor.IsSystem;

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new PooledPlugin(instanceId, descriptor.PluginTypeId, assemblyPath, assemblySha256, config, host, replicas, calls, bindings, timeProvider, egress, loggerFactory, contractBound, budgets, handles);

    public T? TryGetCapability<T>()
        where T : class => null;
}
