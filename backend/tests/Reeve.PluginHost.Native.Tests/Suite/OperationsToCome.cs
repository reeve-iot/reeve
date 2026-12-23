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
        "discovery.scan",
        "onboarding.context",
        "onboarding.complete",

        "menu.get",
        "view.build",
        "diagnostics.collect",
        "diagnostics.view",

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

        "input.redescribe",
        "input.describe_removal",
        "input.sources_removed",

        "notification.send",
        "notification.test",
        "oauth.refresh_context",
        "connection.lost",
        "scenes.list",
        "scenes.activate",
        "push.list",
        "push.delete",
        "oauth.tokens",
        "notify.outputs",
        "notify.send",
        "notify.test",
        "issue.raise",
        "issue.clear",
        "audit.write",
        "connection.acquire",
        "connection.is_owned",
        "connection.release",
        "connection.command",
        "connection.resync",
        "metrics.report",
        "egress.proxy",
        "tls.trust",
        "tls.accepted",
        "tls.rejected",
    ];
}
