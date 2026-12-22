using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed record MatterBridgeLinkConfig(MatterBridgeOptions Options, PluginConfig Plugins)
{
    internal PluginGrantTypeState Grant => GrantOf(Plugins);

    internal static PluginGrantTypeState GrantOf(PluginConfig plugins) =>
        plugins.Grants.KeyState(MatterBridgeWellKnownIds.AdapterType);
}
