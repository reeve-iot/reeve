using Reeve.Application.Generations;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed record MatterBridgeConfigViews(
    IConfigView<MatterBridgeState> Bridge,
    IConfigView<DeviceState> Devices,
    IConfigView<AccessState> Access,
    IConfigView<PluginConfig> Plugins)
{
    internal MatterBridgeConfig? Read() =>
        Bridge.TryGet() is { } bridge && Devices.TryGet() is { } devices && Access.TryGet() is { } access && Plugins.TryGet() is { } plugins
            ? new MatterBridgeConfig(bridge, devices, access, plugins)
            : null;
}

internal sealed record MatterBridgeConfig(MatterBridgeState Bridge, DeviceState Devices, AccessState Access, PluginConfig Plugins)
{
    internal MatterBridgeOptions Options => Bridge.Options;

    internal PluginGrantTypeState Grant => Plugins.Grants.KeyState(MatterBridgeWellKnownIds.AdapterType);
}
