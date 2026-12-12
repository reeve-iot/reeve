using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Adapters;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginAbstractions.Reload;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Plugins;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledExposure
{
    private PooledExposure(
        PooledInputPlugin? input,
        PooledNotificationSink? sink,
        PooledOutputPlugin? output,
        PooledPeerCallHandler? peer,
        IReadOnlySet<string> contracts,
        InstanceFacts facts)
    {
        Input = input;
        Sink = sink;
        Output = output;
        Peer = peer;
        Contracts = contracts;
        Facts = facts;
    }

    public PooledInputPlugin? Input { get; }
    public PooledNotificationSink? Sink { get; }
    public PooledOutputPlugin? Output { get; }
    public PooledPeerCallHandler? Peer { get; }
    public PooledViewProvider? Views { get; private init; }
    public PooledNavigationProvider? Navigation { get; private init; }
    public PooledDiagnostics? Diagnostics { get; private init; }
    public PooledDiagnosticsView? DiagnosticsView { get; private init; }
    public PooledSourceRemovalHandler? SourceRemoval { get; private init; }
    public PooledDiscoveryProvider? Discovery { get; private init; }
    public PooledOnboardingProvider? Onboarding { get; private init; }
    public PooledHttpEndpoint? HttpEndpoint { get; private init; }
    public PooledWebRtcSource? WebRtc { get; private init; }
    public PooledCameraMediaSource? CameraMedia { get; private init; }
    public PooledPlaneIngestSource? PlaneIngest { get; private init; }
    public PooledTelemetryIngestor? Telemetry { get; private init; }
    public PooledDataFrameIngestor? DataFrames { get; private init; }
    public PooledObservationConsumer? Observation { get; private init; }
    public PooledCheckpointSource? Checkpoints { get; private init; }
    public PooledDrainable? Drain { get; private init; }
    public IReadOnlySet<string> Contracts { get; }
    public InstanceFacts Facts { get; }

    private static readonly IReadOnlySet<string> NotExposedRemotely = new HashSet<string>(StringComparer.Ordinal)
    {
        InstanceContracts.CameraWebRtc,
        InstanceContracts.CameraMedia,
        InstanceContracts.CameraPlaneIngest,
        InstanceContracts.AdapterTelemetry,
        InstanceContracts.AdapterDataFrames,
        InstanceContracts.Observation,
        InstanceContracts.ObservationCheckpoints,
        InstanceContracts.Drain,
    };

    public static PooledExposure BuildRemote(
        IPooledInstance owner, IEnumerable<string> contracts, InstanceFacts facts, PooledHandles handles, ILoggerFactory loggerFactory)
    {
        var exposed = contracts.Where(contract => !NotExposedRemotely.Contains(contract)).ToHashSet(StringComparer.Ordinal);
        return Build(owner, new InstanceCapabilities([.. exposed], facts), exposed, static () => null, handles, loggerFactory);
    }

    public static PooledExposure Build(
        IPooledInstance owner,
        InstanceCapabilities capabilities,
        HashSet<string> contracts,
        Func<PooledBinding?> binding,
        PooledHandles handles,
        ILoggerFactory loggerFactory)
    {
        var facts = new InstanceFacts(
            PoolCallLimits.CutMessage(capabilities.Facts.DiscoveryProviderType),
            PoolCallLimits.CutMessage(capabilities.Facts.OnboardingKind),
            PoolCallLimits.CutMessage(capabilities.Facts.OnboardingDisplayName),
            capabilities.Facts.ObservedDataKinds,
            capabilities.Facts.ObservedTelemetry,
            PoolCallLimits.CutMessage(capabilities.Facts.PluginVersion));
        var sink = contracts.Contains(InstanceContracts.NotificationSink) ? new PooledNotificationSink(owner) : null;
        return new PooledExposure(
            contracts.Contains(InstanceContracts.Input) ? new PooledInputPlugin(owner, contracts) : null,
            sink,
            contracts.Contains(InstanceContracts.Output) && sink is null ? new PooledOutputPlugin(owner) : null,
            contracts.Contains(InstanceContracts.PeerCalls) ? new PooledPeerCallHandler(owner) : null,
            contracts,
            facts)
        {
            Views = When(contracts, InstanceContracts.Views, owner, static self => new PooledViewProvider(self)),
            Navigation = When(contracts, InstanceContracts.Navigation, owner, static self => new PooledNavigationProvider(self)),
            Diagnostics = When(contracts, InstanceContracts.Diagnostics, owner, static self => new PooledDiagnostics(self)),
            DiagnosticsView = When(contracts, InstanceContracts.DiagnosticsView, owner, static self => new PooledDiagnosticsView(self)),
            SourceRemoval = When(contracts, InstanceContracts.SourceRemoval, owner, static self => new PooledSourceRemovalHandler(self)),
            Discovery = When(contracts, InstanceContracts.Discovery, owner, static self => new PooledDiscoveryProvider(self)),
            Onboarding = When(contracts, InstanceContracts.Onboarding, owner, static self => new PooledOnboardingProvider(self)),
            HttpEndpoint = When(contracts, InstanceContracts.HttpEndpoint, owner, static self => new PooledHttpEndpoint(self)),
            WebRtc = contracts.Contains(InstanceContracts.CameraWebRtc) ? new PooledWebRtcSource(owner, binding, handles, loggerFactory) : null,
            CameraMedia = When(contracts, InstanceContracts.CameraMedia, owner, static self => new PooledCameraMediaSource(self)),
            PlaneIngest = When(contracts, InstanceContracts.CameraPlaneIngest, owner, static self => new PooledPlaneIngestSource(self)),
            Telemetry = When(contracts, InstanceContracts.AdapterTelemetry, owner, static self => new PooledTelemetryIngestor(self)),
            DataFrames = When(contracts, InstanceContracts.AdapterDataFrames, owner, static self => new PooledDataFrameIngestor(self)),
            Observation = contracts.Contains(InstanceContracts.Observation) ? new PooledObservationConsumer(owner, facts) : null,
            Checkpoints = When(contracts, InstanceContracts.ObservationCheckpoints, owner, static self => new PooledCheckpointSource(self)),
            Drain = When(contracts, InstanceContracts.Drain, owner, static self => new PooledDrainable(self)),
        };
    }

    public T? TryGetCapability<T>(IReevePlugin self)
        where T : class
    {
        if (!TryFirstCapability<T>(self, out var capability))
        {
            TrySecondCapability<T>(out capability);
        }

        return capability as T;
    }

    private bool TryFirstCapability<T>(IReevePlugin self, out object? capability)
    {
        if (typeof(T) == typeof(IReevePlugin))
        {
            capability = self;
            return true;
        }

        if (typeof(T) == typeof(IInputPlugin))
        {
            capability = Input;
            return true;
        }

        if (typeof(T) == typeof(INotificationSink))
        {
            capability = Sink;
            return true;
        }

        if (typeof(T) == typeof(IOutputPlugin))
        {
            capability = Sink ?? (object?)Output;
            return true;
        }

        if (typeof(T) == typeof(IPeerCallHandler))
        {
            capability = Peer;
            return true;
        }

        if (typeof(T) == typeof(IPluginViewProvider))
        {
            capability = Views;
            return true;
        }

        if (typeof(T) == typeof(IPluginNavigationProvider))
        {
            capability = Navigation;
            return true;
        }

        if (typeof(T) == typeof(IPluginDiagnostics))
        {
            capability = Diagnostics;
            return true;
        }

        if (typeof(T) == typeof(IPluginDiagnosticsView))
        {
            capability = DiagnosticsView;
            return true;
        }

        if (typeof(T) == typeof(IDeviceSourceRemovalHandler))
        {
            capability = SourceRemoval;
            return true;
        }

        capability = null;
        return false;
    }

    private void TrySecondCapability<T>(out object? capability)
    {
        if (typeof(T) == typeof(IDiscoveryProvider))
        {
            capability = Discovery;
            return;
        }

        if (typeof(T) == typeof(IDeviceOnboardingProvider))
        {
            capability = Onboarding;
            return;
        }

        if (typeof(T) == typeof(IHttpEndpointPlugin))
        {
            capability = HttpEndpoint;
            return;
        }

        if (typeof(T) == typeof(ICameraWebRtcSource))
        {
            capability = WebRtc;
            return;
        }

        if (typeof(T) == typeof(ICameraMediaSource))
        {
            capability = CameraMedia;
            return;
        }

        if (typeof(T) == typeof(ICameraPlaneIngestSource))
        {
            capability = PlaneIngest;
            return;
        }

        if (typeof(T) == typeof(IAdapterTelemetryIngestor))
        {
            capability = Telemetry;
            return;
        }

        if (typeof(T) == typeof(IAdapterDataFrameIngestor))
        {
            capability = DataFrames;
            return;
        }

        if (typeof(T) == typeof(IAdapterObservationConsumer))
        {
            capability = Observation;
            return;
        }

        if (typeof(T) == typeof(IAdapterObservationCheckpointSource))
        {
            capability = Checkpoints;
            return;
        }

        if (typeof(T) == typeof(IPluginDrainable))
        {
            capability = Drain;
            return;
        }

        capability = null;
    }

    private static T? When<T>(HashSet<string> contracts, string contract, IPooledInstance owner, Func<IPooledInstance, T> create)
        where T : class =>
        contracts.Contains(contract) ? create(owner) : null;
}
