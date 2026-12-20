using System.Text;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class CameraTargets
{
    public const string MediaOrigin = "plugin.camera.media-origin";
    public const string PlaneIngest = "plugin.camera.plane-ingest";
    public const string CanNegotiate = "plugin.camera.webrtc.can-negotiate";
    public const string Open = "plugin.camera.webrtc.open";
    public const string Send = "plugin.camera.webrtc.send";
    public const string Close = "plugin.camera.webrtc.close";
}

public static class CameraHostTargets
{
    public const string Signal = "host.camera.signal";
}

[JsonConverter(typeof(StrictStringEnumConverter<CameraSignalKindWire>))]
public enum CameraSignalKindWire
{
    Offer,
    Answer,
    Candidate,
    End,
}

[JsonConverter(typeof(StrictStringEnumConverter<CameraEndReasonWire>))]
public enum CameraEndReasonWire
{
    Unknown,
    HungUp,
    Busy,
    OutOfResources,
    IceFailed,
    Timeout,
    Unsupported,
}

[JsonConverter(typeof(StrictStringEnumConverter<PlaneIngestKindWire>))]
public enum PlaneIngestKindWire
{
    Pull,
    HostNegotiated,
}

public sealed record CameraSourceRequest(Guid InstanceId, string SourceId);

public sealed record MediaOriginWire(
    string BaseUri,
    string? SnapshotPath,
    string? MseStreamPath,
    IReadOnlyDictionary<string, string> Headers,
    string? EventSnapshotPathTemplate,
    string? EventClipPathTemplate)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("Headers = ").Append(FlowWirePrint.Names(Headers.Keys))
            .Append(", SnapshotPath = ").Append(Set(SnapshotPath))
            .Append(", MseStreamPath = ").Append(Set(MseStreamPath))
            .Append(", EventSnapshotPathTemplate = ").Append(Set(EventSnapshotPathTemplate))
            .Append(", EventClipPathTemplate = ").Append(Set(EventClipPathTemplate));
        return true;
    }

    private static string Set(string? path) => path is null ? "unset" : "set";
}

public sealed record MediaOriginAnswer(MediaOriginWire? Origin);

public sealed record SignalWire(
    CameraSignalKindWire Kind,
    string? Sdp,
    string? Candidate,
    string? SdpMid,
    int? SdpMLineIndex,
    string? Reason,
    CameraEndReasonWire EndReason,
    string? Via)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Kind = ").Append(Kind.ToString()).Append(", EndReason = ").Append(EndReason.ToString());
        return true;
    }
}

public sealed record CanNegotiateAnswer(bool Value);

public sealed record WebRtcOpenRequest(Guid InstanceId, string SourceId, Guid SessionId, Guid ViewerBinding, string? ViewerHome);

public sealed record WebRtcOpenAnswer(bool Opened, CameraEndReasonWire Reason, string? Detail);

public sealed record WebRtcSendRequest(Guid InstanceId, Guid SessionId, SignalWire Signal);

public sealed record WebRtcSessionRef(Guid InstanceId, Guid SessionId);

public sealed record CameraSignalRequest(Guid InstanceId, Guid SessionId, SignalWire Signal);

public sealed record PlaneIngestWire(PlaneIngestKindWire Kind, string? Address, string? Username, string? Password)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Kind = ").Append(Kind.ToString());
        return true;
    }
}

public sealed record PlaneIngestAnswer(PlaneIngestWire? Ingest);

public static class CameraWireMapping
{
    public static MediaOriginWire ToWire(CameraMediaOrigin origin) =>
        new(
            origin.BaseUri.OriginalString,
            origin.SnapshotPath,
            origin.MseStreamPath,
            origin.Headers,
            origin.EventSnapshotPathTemplate,
            origin.EventClipPathTemplate);

    public static PlaneIngestWire ToWire(CameraPlaneIngest ingest) =>
        new(ToWire(ingest.Kind), ingest.Address?.OriginalString, ingest.Username, ingest.Password);

    public static PlaneIngestKindWire ToWire(CameraPlaneIngestKind kind) => kind switch
    {
        CameraPlaneIngestKind.Pull => PlaneIngestKindWire.Pull,
        CameraPlaneIngestKind.HostNegotiated => PlaneIngestKindWire.HostNegotiated,
        _ => throw new InvalidOperationException("The plane ingest kind is not one the protocol carries."),
    };

    public static CameraPlaneIngestKind ToSdk(PlaneIngestKindWire kind) => kind switch
    {
        PlaneIngestKindWire.Pull => CameraPlaneIngestKind.Pull,
        PlaneIngestKindWire.HostNegotiated => CameraPlaneIngestKind.HostNegotiated,
        _ => throw new InvalidOperationException("The plane ingest kind is not one the protocol carries."),
    };

    public static SignalWire ToWire(CameraSignal signal) =>
        new(ToWire(signal.Kind), signal.Sdp, signal.Candidate, signal.SdpMid, signal.SdpMLineIndex, signal.Reason, ToWire(signal.EndReason), signal.Via);

    public static CameraSignal ToSdk(SignalWire signal) =>
        new(ToSdk(signal.Kind), signal.Sdp, signal.Candidate, signal.SdpMid, signal.SdpMLineIndex, signal.Reason, ToSdk(signal.EndReason)) { Via = signal.Via };

    public static CameraSignalKindWire ToWire(CameraSignalKind kind) => kind switch
    {
        CameraSignalKind.Offer => CameraSignalKindWire.Offer,
        CameraSignalKind.Answer => CameraSignalKindWire.Answer,
        CameraSignalKind.Candidate => CameraSignalKindWire.Candidate,
        CameraSignalKind.End => CameraSignalKindWire.End,
        _ => throw new InvalidOperationException("The signal kind is not one the protocol carries."),
    };

    public static CameraSignalKind ToSdk(CameraSignalKindWire kind) => kind switch
    {
        CameraSignalKindWire.Offer => CameraSignalKind.Offer,
        CameraSignalKindWire.Answer => CameraSignalKind.Answer,
        CameraSignalKindWire.Candidate => CameraSignalKind.Candidate,
        CameraSignalKindWire.End => CameraSignalKind.End,
        _ => throw new InvalidOperationException("The signal kind is not one the protocol carries."),
    };

    public static CameraEndReasonWire ToWire(CameraEndReason reason) => reason switch
    {
        CameraEndReason.Unknown => CameraEndReasonWire.Unknown,
        CameraEndReason.HungUp => CameraEndReasonWire.HungUp,
        CameraEndReason.Busy => CameraEndReasonWire.Busy,
        CameraEndReason.OutOfResources => CameraEndReasonWire.OutOfResources,
        CameraEndReason.IceFailed => CameraEndReasonWire.IceFailed,
        CameraEndReason.Timeout => CameraEndReasonWire.Timeout,
        CameraEndReason.Unsupported => CameraEndReasonWire.Unsupported,
        _ => throw new InvalidOperationException("The end reason is not one the protocol carries."),
    };

    public static CameraEndReason ToSdk(CameraEndReasonWire reason) => reason switch
    {
        CameraEndReasonWire.Unknown => CameraEndReason.Unknown,
        CameraEndReasonWire.HungUp => CameraEndReason.HungUp,
        CameraEndReasonWire.Busy => CameraEndReason.Busy,
        CameraEndReasonWire.OutOfResources => CameraEndReason.OutOfResources,
        CameraEndReasonWire.IceFailed => CameraEndReason.IceFailed,
        CameraEndReasonWire.Timeout => CameraEndReason.Timeout,
        CameraEndReasonWire.Unsupported => CameraEndReason.Unsupported,
        _ => throw new InvalidOperationException("The end reason is not one the protocol carries."),
    };
}
