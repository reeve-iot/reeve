using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost;

internal static class PoolEndpointSets
{
    public static IReadOnlyList<IPoolInstanceEndpoints> All { get; } =
        [new PeerCallEndpoints(), new FeedInstanceEndpoints(), new LeaseInstanceEndpoints(), new ActionFlowEndpoints(), new ViewEndpoints(), new DiagnosticsEndpoints(), new RemovalEndpoints(), new DiscoveryEndpoints(), new OnboardingEndpoints(), new HttpEndpointEndpoints(), new CameraEndpoints(), new AdapterEndpoints(), new ObservationEndpoints(), new DrainEndpoints()];

    public static IReadOnlyList<IPoolTypeEndpoints> Types { get; } = [new BlockTypeEndpoints(), new FlowTypeEndpoints(), new TriggerTypeEndpoints(), new AlertTypeEndpoints()];
}
