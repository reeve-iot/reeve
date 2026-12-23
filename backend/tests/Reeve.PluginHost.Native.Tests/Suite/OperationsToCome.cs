namespace Reeve.PluginHost.Native.Tests.Suite;

internal static class OperationsToCome
{
    public static string[] Names { get; } =
    [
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
    ];
}
