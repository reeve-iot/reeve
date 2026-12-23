using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Native;

internal sealed partial class NativeFactory(NativeType type, PluginFactoryDescriptor declared) : IPluginFactory
{
    public string PluginTypeId => type.PluginTypeId;

    public string DisplayName => declared.DisplayName;

    public string Description => declared.Description;

    public PluginCategory Category => declared.Category;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => declared.ConfigurationSchema;

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers => declared.DiscoveryMatchers;

    public IReadOnlyList<string> RequestedPermissions => declared.RequestedPermissions;

    public IReadOnlyList<string> RequestedDeviceTypes => declared.RequestedDeviceTypes;

    public IReadOnlyList<string> RequestedHosts => declared.RequestedHosts;

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        made = new NativePlugin(type, config, host) { InstanceId = instanceId };
}
