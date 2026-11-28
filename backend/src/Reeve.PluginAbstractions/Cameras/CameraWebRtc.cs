namespace Reeve.PluginAbstractions.Cameras;

/// <summary>The four messages a negotiation is made of. The host relays them and reads none of their
/// payloads — an offer it parsed would be a defect, not a feature.</summary>
public enum CameraSignalKind
{
    Offer,
    Answer,
    Candidate,
    End,
}

/// <summary>Why a negotiation ended or was refused, in terms every camera can express. Matter maps these
/// onto its own mandatory end-reason enum; a back end with no vocabulary of its own uses Unknown.</summary>
public enum CameraEndReason
{
    Unknown,
    HungUp,
    Busy,
    OutOfResources,
    IceFailed,
    Timeout,
    Unsupported,
}

/// <summary>Which hop produced an answer, for a viewer that cannot tell from the SDP. Host-set: a plugin
/// answers for the camera it speaks for, and the host names anything it put in front of that.</summary>
public static class CameraAnswerVia
{
    public const string Camera = "camera";

    public const string MediaPlane = "media-plane";
}

/// <summary>One signalling message; Sdp and Candidate are opaque strings nothing in the host interprets.</summary>
public sealed record CameraSignal(
    CameraSignalKind Kind,
    string? Sdp = null,
    string? Candidate = null,
    string? SdpMid = null,
    int? SdpMLineIndex = null,
    string? Reason = null,
    CameraEndReason EndReason = CameraEndReason.Unknown)
{
    /// <summary>Set by the host on an Answer and ignored on every other kind. A plugin leaves it alone:
    /// the host reads its absence as the camera's own answer, which is what a plugin's answer is.</summary>
    public string? Via { get; init; }
}

/// <summary>Where a plugin raises a signal coming from the camera. An interface rather than a delegate so
/// the host can say something new later without changing a signature a plugin has compiled against.</summary>
public interface ICameraSignalSink
{
    /// <summary>Delivers one signal towards the viewer, in order. A plugin whose own transport cannot
    /// preserve that order must restore it before calling.</summary>
    ValueTask RaiseAsync(CameraSignal signal, CancellationToken cancellationToken = default);
}

/// <summary>What the host decided before the plugin saw the session — nothing, today. It carried ICE
/// servers and a transport policy while the host ran a relay; the media plane took over that job.</summary>
public sealed record CameraWebRtcSessionOptions()
{
}

/// <summary>A live negotiation with one camera. Disposing it ends the session on the device, which is why
/// there is no explicit close: a viewer that vanishes must not leave an encoder running.</summary>
public interface ICameraWebRtcSession : IAsyncDisposable
{
    /// <summary>Delivers one signal from the viewer to the camera. A throw ends the negotiation; the host
    /// does not retry it.</summary>
    ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default);
}

/// <summary>What a plugin answers when asked to negotiate: a session, or a refusal that says why. The
/// reference camera has one encoder, so "busy" is the ordinary answer rather than an edge case.</summary>
public sealed record CameraWebRtcOpening(
    ICameraWebRtcSession? Session,
    CameraEndReason Reason = CameraEndReason.Unknown,
    string? Detail = null)
{
    /// <summary>This device has no WebRTC at all, which is not a failure.</summary>
    public static readonly CameraWebRtcOpening NotSupported = new(null, CameraEndReason.Unsupported);

    public static CameraWebRtcOpening Open(ICameraWebRtcSession session) => new(session);

    /// <summary>Refused for a reason the viewer is shown, so name the device rather than the gate.</summary>
    public static CameraWebRtcOpening Refused(CameraEndReason reason, string detail) =>
        new(null, reason, detail);
}

/// <summary>Optional interface for a plugin whose cameras negotiate a peer connection with the viewer.
/// The host relays SDP and ICE and carries no media; a terminating plugin uses ICameraMediaSource.</summary>
public interface ICameraWebRtcSource
{
    /// <summary>Opens a negotiation. The sink is live from this call until the session is disposed, and
    /// the call must be all or nothing — allocating on the device and then throwing leaks an encoder.</summary>
    ValueTask<CameraWebRtcOpening> OpenWebRtcSessionAsync(
        string deviceSourceId,
        CameraWebRtcSessionOptions options,
        ICameraSignalSink sink,
        CancellationToken cancellationToken = default);

    /// <summary>Whether THIS device could negotiate right now, without allocating anything on it. Override
    /// where a replica does not hold the workload, so the host advertises nothing it will then refuse.</summary>
    ValueTask<bool> CanNegotiateAsync(
        string deviceSourceId,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
}
