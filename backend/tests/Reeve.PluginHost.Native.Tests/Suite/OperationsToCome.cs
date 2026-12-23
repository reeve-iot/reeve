namespace Reeve.PluginHost.Native.Tests.Suite;

internal static class OperationsToCome
{
    public static string[] Names { get; } =
    [
        "config_flow.start",
        "config_flow.submit",
        "config_flow.ended",
        "repair_flow.start",
        "repair_flow.submit",
        "action_flow.start",
        "action_flow.submit",
        "action_flow.ended",

        "camera.plane_ingest",
        "camera.can_negotiate",
        "camera.session_open",
        "camera.session_signal",
        "camera.session_close",
        "camera.signal",

        "peer.call",
        "drain.capture",
        "drain.restore",
        "peers.list",
        "peers.invoke",

        "oauth.refresh_context",
    ];
}
