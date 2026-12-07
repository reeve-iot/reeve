using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.PluginPackaging.Declarations;

public sealed record PluginTypeDescriptor(string PluginTypeId, PluginFactoryDescriptor? Factory, PluginPartsDescriptor Parts);

public sealed record PluginFactoryDescriptor(
    string DisplayName,
    string Description,
    PluginCategory Category,
    IReadOnlyList<PluginConfigField> ConfigurationSchema,
    IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers,
    IReadOnlyList<string> RequestedPermissions,
    IReadOnlyList<string> RequestedDeviceTypes,
    IReadOnlyList<string> RequestedHosts,
    bool SupportsConfigFlow);
