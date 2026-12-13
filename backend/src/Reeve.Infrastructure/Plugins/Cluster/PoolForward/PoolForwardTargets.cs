using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolForwardTargets
{
    public const string OAuthRefreshContextRead = "plugin.oauth.refresh-context.read";

    public const string InstanceReload = "plugin.instance.reload";

    public const string ReloadPreviewRead = "plugin.instance.reload-preview.read";

    private static readonly HashSet<string> Forwardable = new(StringComparer.Ordinal)
    {
        InputTargets.Resync,
        InputTargets.Command,
        InputTargets.TypedCommand,
        InputTargets.Redescribe,
        SinkTargets.Notify,
        SinkTargets.TestNotify,
        PeerTargets.Call,
        ViewTargets.Build,
        DiagnosticsTargets.Collect,
        DiagnosticsTargets.View,
        RemovalTargets.Describe,
        RemovalTargets.Removed,
        DiscoveryTargets.Discover,
        OnboardingTargets.Context,
        OnboardingTargets.Complete,
        EndpointTargets.Handle,
        CameraTargets.MediaOrigin,
        CameraTargets.PlaneIngest,
        CameraTargets.CanNegotiate,
        CameraTargets.Open,
        CameraTargets.Send,
        CameraTargets.Close,
        FlowTargets.ActionStart,
        FlowTargets.ActionEnded,
        LifecycleTargets.Menu,
        AdapterTargets.Discovered,
        AdapterTargets.State,
        AdapterTargets.DataFrame,
        OAuthRefreshContextRead,
        InstanceReload,
        ReloadPreviewRead,
    };

    public static bool IsForwardable(string target) => Forwardable.Contains(target);

    public static bool PlacesItself(string target) => string.Equals(target, InstanceReload, StringComparison.Ordinal);

    public static bool NeedsHttpEndpointGrant(string target) => string.Equals(target, EndpointTargets.Handle, StringComparison.Ordinal);
}
