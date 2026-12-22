using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginInstanceManager
{
    public bool IsSingleCopy(Guid instanceId) =>
        GetPluginTypeId(instanceId) is { } pluginTypeId && poolHostRule.SingleCopyFor(pluginTypeId);

    private RemotePlugin? RemoteOf(Guid instanceId) =>
        remotePlugins().Find(instanceId) is { } remote && IsHandedOut(remote) ? remote : null;

    private IEnumerable<RemotePlugin> RemoteInstances() =>
        remotePlugins().All().Where(IsHandedOut);

    private IEnumerable<RemotePlugin> RemoteInstancesOf(string pluginTypeId) =>
        RemoteInstances().Where(remote => string.Equals(remote.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase));

    private T? RemoteCapability<T>(Guid instanceId)
        where T : class =>
        RemoteOf(instanceId) is { } remote ? PluginCapabilities.Of<T>(remote.Plugin) : null;

    private static IEnumerable<(Guid InstanceId, T Plugin)> CapabilitiesOf<T>(IEnumerable<RemotePlugin> instances)
        where T : class =>
        instances
            .Select(remote => (remote.InstanceId, Plugin: PluginCapabilities.Of<T>(remote.Plugin)))
            .Where(item => item.Plugin is not null)
            .Select(item => (item.InstanceId, item.Plugin!));

    private bool IsHandedOut(RemotePlugin remote) =>
        eligibility.IsEligible
        && (remote.Plugin is not GrainPooledInstance supervised || supervised.AssignedElsewhere() is null);
}
