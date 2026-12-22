using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed record MatterBridgeViews(
    IConfigView<MatterBridgeState> Matter,
    IConfigView<DeviceState> Devices,
    IConfigView<PluginConfig> Plugins);
