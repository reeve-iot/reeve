using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost;

internal static class PoolEndpointSets
{
    public static IReadOnlyList<IPoolInstanceEndpoints> All { get; } =
        [new PeerCallEndpoints(), new ActionFlowEndpoints(), new FlowStepEndpoints(), new ViewEndpoints(), new DiagnosticsEndpoints(), new RemovalEndpoints(), new DiscoveryEndpoints(), new OnboardingEndpoints(), new HttpEndpointEndpoints(), new CameraEndpoints(), new AdapterEndpoints(), new ObservationEndpoints(), new DrainEndpoints(), new OAuthRefreshContextEndpoints()];

    public static IReadOnlyList<IPoolTypeEndpoints> Types { get; } = [new BlockTypeEndpoints(), new FlowTypeEndpoints(), new TriggerTypeEndpoints(), new AlertTypeEndpoints()];
}
