using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginAbstractions.Reload;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Instances;

internal static class PluginContracts
{
    private static readonly Dictionary<Type, string> Names = new()
    {
        [typeof(IPluginViewProvider)] = InstanceContracts.Views,
        [typeof(IInstanceActionFlowProvider)] = InstanceContracts.Actions,
        [typeof(IPluginDiagnostics)] = InstanceContracts.Diagnostics,
        [typeof(IPluginDiagnosticsView)] = InstanceContracts.DiagnosticsView,
        [typeof(IDiscoveryProvider)] = InstanceContracts.Discovery,
        [typeof(IDeviceOnboardingProvider)] = InstanceContracts.Onboarding,
        [typeof(IHttpEndpointPlugin)] = InstanceContracts.HttpEndpoint,
        [typeof(IDeviceSourceRemovalHandler)] = InstanceContracts.SourceRemoval,
        [typeof(IInstanceRemovalHandler)] = InstanceContracts.InstanceRemoval,
        [typeof(ICameraWebRtcSource)] = InstanceContracts.CameraWebRtc,
        [typeof(ICameraMediaSource)] = InstanceContracts.CameraMedia,
        [typeof(ICameraPlaneIngestSource)] = InstanceContracts.CameraPlaneIngest,
        [typeof(IAdapterTelemetryIngestor)] = InstanceContracts.AdapterTelemetry,
        [typeof(IAdapterDataFrameIngestor)] = InstanceContracts.AdapterDataFrames,
        [typeof(IPluginDrainable)] = InstanceContracts.Drain,
    };

    public static string NameOf(Type contract) => Names[contract];

    public static InstanceCapabilities Of(IReevePlugin plugin, string? version)
    {
        var contracts = new List<string>();
        void Add(bool present, string contract)
        {
            if (present)
            {
                contracts.Add(contract);
            }
        }

        Add(plugin is IInputPlugin, InstanceContracts.Input);
        Add(plugin is IInputPlugin { SupportsTypedCommands: true }, InstanceContracts.InputTypedCommands);
        Add(plugin is IInputPlugin { SupportsRedescribe: true }, InstanceContracts.InputRedescribe);
        Add(plugin is IOutputPlugin, InstanceContracts.Output);
        Add(plugin is INotificationSink, InstanceContracts.NotificationSink);
        Add(plugin is IPeerCallHandler { ExposesPeerCalls: true }, InstanceContracts.PeerCalls);
        Add(plugin is IPluginViewProvider, InstanceContracts.Views);
        Add(plugin is IPluginNavigationProvider, InstanceContracts.Navigation);
        Add(plugin is IInstanceActionFlowProvider, InstanceContracts.Actions);
        Add(plugin is IPluginDiagnostics, InstanceContracts.Diagnostics);
        Add(plugin is IPluginDiagnosticsView, InstanceContracts.DiagnosticsView);
        Add(plugin is IDiscoveryProvider, InstanceContracts.Discovery);
        Add(plugin is IDeviceOnboardingProvider, InstanceContracts.Onboarding);
        Add(plugin is IHttpEndpointPlugin, InstanceContracts.HttpEndpoint);
        Add(plugin is IDeviceSourceRemovalHandler, InstanceContracts.SourceRemoval);
        Add(plugin is IInstanceRemovalHandler, InstanceContracts.InstanceRemoval);
        Add(plugin is ICameraWebRtcSource, InstanceContracts.CameraWebRtc);
        Add(plugin is ICameraMediaSource, InstanceContracts.CameraMedia);
        Add(plugin is ICameraPlaneIngestSource, InstanceContracts.CameraPlaneIngest);
        Add(plugin is IAdapterTelemetryIngestor, InstanceContracts.AdapterTelemetry);
        Add(plugin is IAdapterDataFrameIngestor, InstanceContracts.AdapterDataFrames);
        Add(plugin is IPluginDrainable, InstanceContracts.Drain);
        var onboarding = plugin as IDeviceOnboardingProvider;
        return new InstanceCapabilities(
            contracts,
            new InstanceFacts(
                (plugin as IDiscoveryProvider)?.ProviderType,
                onboarding?.OnboardingKind,
                onboarding?.DisplayName,
                version));
    }
}
