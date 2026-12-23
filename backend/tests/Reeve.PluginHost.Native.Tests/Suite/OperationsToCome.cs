namespace Reeve.PluginHost.Native.Tests.Suite;

internal static class OperationsToCome
{
    public static string[] Names { get; } =
    [
        "script.devices.control",
        "script.devices.raw_properties",
        "script.devices.get",
        "script.devices.list",
        "script.devices.many",
        "script.devices.history",
        "script.scenes.activate",
        "script.scenes.list",
        "script.scenes.get",
        "script.workflows.list",
        "script.workflows.get",
        "script.workflows.trigger",
        "script.helpers.get",
        "script.helpers.list",
        "script.helpers.set",
        "script.helpers.increment",
        "script.rooms",
        "script.home",
        "script.notify",
        "script.clock",
        "script.http_check",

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
    ];
}
