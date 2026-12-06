namespace Reeve.PluginHost.Protocol.Plugins;

public static class InstanceContracts
{
    public const string Input = "input";
    public const string InputTypedCommands = "input.typed-commands";
    public const string InputRedescribe = "input.redescribe";
    public const string Output = "output";
    public const string NotificationSink = "notification-sink";
    public const string PeerCalls = "peer-calls";
    public const string Views = "views";
    public const string Navigation = "navigation";
    public const string Actions = "actions";
    public const string Diagnostics = "diagnostics";
    public const string DiagnosticsView = "diagnostics-view";
    public const string Discovery = "discovery";
    public const string Onboarding = "onboarding";
    public const string HttpEndpoint = "http-endpoint";
    public const string SourceRemoval = "source-removal";
    public const string CameraWebRtc = "camera.webrtc";
    public const string CameraMedia = "camera.media";
    public const string CameraPlaneIngest = "camera.plane-ingest";
    public const string AdapterTelemetry = "adapter.telemetry";
    public const string AdapterDataFrames = "adapter.data-frames";
    public const string Observation = "adapter.observation";
    public const string ObservationCheckpoints = "adapter.observation-checkpoints";
    public const string Drain = "drain";

    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Input,
        InputTypedCommands,
        InputRedescribe,
        Output,
        NotificationSink,
        PeerCalls,
        Views,
        Navigation,
        Actions,
        Diagnostics,
        DiagnosticsView,
        Discovery,
        Onboarding,
        HttpEndpoint,
        SourceRemoval,
        CameraWebRtc,
        CameraMedia,
        CameraPlaneIngest,
        AdapterTelemetry,
        AdapterDataFrames,
        Observation,
        ObservationCheckpoints,
        Drain,
    };
}
