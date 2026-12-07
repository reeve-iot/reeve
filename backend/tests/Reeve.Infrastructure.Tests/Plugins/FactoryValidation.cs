using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Tests.Plugins;

internal static class FactoryValidation
{
    public static IReadOnlyList<string> Validate(IPluginFactory factory, IReadOnlyCollection<string>? manifestHosts = null)
    {
        var descriptor = DescriptorOf(factory);
        return
        [
            .. PluginFactoryRules.ValidateDeclared(factory.PluginTypeId, descriptor),
            .. PluginConfigHostToken.DeclaredFaults(descriptor, factory.PluginTypeId, manifestHosts).Select(fault => fault.Message),
        ];
    }

    public static IReadOnlyList<PluginConfigHostFault> Faults(IPluginFactory factory, IEnumerable<string>? manifestHosts) =>
        PluginConfigHostToken.DeclaredFaults(DescriptorOf(factory), factory.PluginTypeId, manifestHosts);

    private static PluginFactoryDescriptor DescriptorOf(IPluginFactory factory) => new(
        factory.DisplayName,
        factory.Description,
        factory.Category,
        [.. factory.ConfigurationSchema],
        [.. factory.DiscoveryMatchers],
        [.. factory.RequestedPermissions ?? []],
        [.. factory.RequestedDeviceTypes ?? []],
        [.. factory.RequestedHosts ?? []],
        false);
}
