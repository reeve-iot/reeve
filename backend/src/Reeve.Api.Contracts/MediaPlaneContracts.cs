namespace Reeve.Contracts;

/// <summary>What the deployment actually rendered, as three independent facts. There is no feature flag
/// behind this: the backend computes each one from the options it bound, so it cannot disagree with reality.</summary>
public sealed record MediaPlaneDeployment(
    bool PlaneConfigured,
    bool RemuxConfigured,
    bool ServesIngest,
    IReadOnlyList<string> MissingSettings);

/// <summary><c>Declared</c> is what the operator asked for, <c>Effective</c> that AND the deployment, so the
/// UI can tell "nothing serves this" apart from "someone turned it off".</summary>
public sealed record MediaPlaneSwitchState(bool Declared, bool Effective, string? DisabledReason);

/// <param name="ForceTranscode">A testing aid: re-encode even a stream the rung's consumers could
/// already decode. It can only ever be effective while <paramref name="Transcoding"/> is.</param>
public sealed record MediaPlaneSwitchSet(
    MediaPlaneSwitchState WebRtc,
    MediaPlaneSwitchState Fmp4,
    MediaPlaneSwitchState Transcoding,
    MediaPlaneSwitchState ForceTranscode);

/// <param name="IngestSessionsOnThisReplica">Process-local, and named so. The plane's ingest negotiations
/// live in one replica's memory; an unlabelled figure would be a lie on a multi-replica install.</param>
public sealed record MediaPlaneAggregates(
    int RegisteredPaths,
    int WebRtcSessions,
    int RtspReaders,
    int TranscodedStreams,
    int IngestSessionsOnThisReplica,
    int IngestCapacityOnThisReplica);

/// <summary>The ladder derived from one configured number, which nobody reconstructs from memory while
/// debugging a cut negotiation.</summary>
public sealed record MediaPlaneTimeouts(
    double PlaneReadTimeoutSeconds,
    double IngestBudgetSeconds,
    double WhepWaitSeconds);

public sealed record MediaPlaneStatusResponse(
    MediaPlaneDeployment Deployment,
    bool ControlApiReachable,
    bool RemuxReachable,
    MediaPlaneSwitchSet Switches,
    MediaPlaneAggregates Aggregates,
    MediaPlaneTimeouts Timeouts,
    string? EncoderHardware,
    MediaPlaneViewerIceStatus? ViewerIce = null);

/// <summary>Present only while viewer ICE is on. True when the last five answered negotiations in 15 minutes
/// found no plane address a viewer outside the LAN could reach.</summary>
public sealed record MediaPlaneViewerIceStatus(bool PlaneHasNoOffLanAddress);

/// <summary><c>IceFailed</c> is <c>FellBack + NoFallback</c>, failures reported with ICE never connected. <c>Unreported</c>
/// answered sessions stay in <c>Answered</c>. <c>Share</c> is <c>IceFailed / Answered</c>, null while nothing was answered.</summary>
public sealed record MediaPlaneViewerFailureShare(
    int Answered,
    int IceFailed,
    int FellBack,
    int NoFallback,
    int Unreported,
    double? Share);

/// <summary><c>ViewerNetwork</c> is <c>home</c>, <c>outside</c> or <c>unknown</c>; <c>Result</c> is <c>connected</c>,
/// <c>fell-back</c>, <c>no-fallback</c> or <c>unreported</c>.</summary>
public sealed record MediaPlaneViewerStatsBucket(string ViewerNetwork, string Result, string? Pair, int Count);

/// <summary><c>Outside</c> is the answered <c>outside</c> viewers, the figure the TURN decision reads. <c>NoSrflx</c> is
/// the answered viewers with no srflx while the plane had a public address.</summary>
public sealed record MediaPlaneViewerStatsResponse(
    string Window,
    int Negotiations,
    int Answered,
    IReadOnlyList<MediaPlaneViewerStatsBucket> Buckets,
    MediaPlaneViewerFailureShare Outside,
    MediaPlaneViewerFailureShare NoSrflx);

/// <summary>One plane path resolved to its camera. No <c>source</c>: that field carries the camera's own
/// password. A path no camera claims is an <c>OrphanPaths</c> entry, so both device members are known here.</summary>
public sealed record MediaPlaneCameraRow(
    string Path,
    Guid DeviceId,
    string DeviceName,
    string? PublishedVideoCodec,
    bool Ready,
    DateTimeOffset? ReadySinceUtc,
    int Readers,
    long BytesReceived,
    long BytesSent,
    bool Transcoded,
    string? TranscodeHardware);

/// <param name="OrphanPaths">Every path the plane holds that no camera in this household claims, the
/// plane's own and an operator's hand-written ones included. Unfiltered, unlike what the sweep removes.</param>
public sealed record MediaPlaneCamerasResponse(
    IReadOnlyList<MediaPlaneCameraRow> Cameras,
    IReadOnlyList<string> OrphanPaths);

/// <param name="Available">go2rtc answered with an accelerator name rather than <c>ERROR</c>.</param>
public sealed record MediaPlaneHardwareProbeEntry(
    string Codec,
    string RequestedAccelerator,
    bool Available,
    string? ReportedName);

public sealed record MediaPlaneHardwareResponse(
    string? ConfiguredEncoderHardware,
    bool RemuxReachable,
    DateTimeOffset ProbedAtUtc,
    IReadOnlyList<MediaPlaneHardwareProbeEntry> Entries);

public sealed record UpdateMediaPlaneSwitchesRequest(
    bool WebRtcEnabled,
    bool Fmp4Enabled,
    bool TranscodingEnabled,
    bool ForceTranscodeEnabled = false);
