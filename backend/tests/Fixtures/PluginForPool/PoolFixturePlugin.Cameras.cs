using Reeve.PluginAbstractions.Cameras;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin : ICameraWebRtcSource, ICameraMediaSource, ICameraPlaneIngestSource
{
    public ValueTask<CameraWebRtcOpening> OpenWebRtcSessionAsync(string deviceSourceId, CameraWebRtcSessionOptions options, ICameraSignalSink sink, CancellationToken cancellationToken = default) =>
        OpenFixtureWebRtcAsync(deviceSourceId, sink);

    public ValueTask<bool> CanNegotiateAsync(string deviceSourceId, CancellationToken cancellationToken = default) =>
        CanFixtureNegotiateAsync(deviceSourceId);

    public ValueTask<CameraMediaOrigin?> GetMediaOriginAsync(string deviceSourceId, CancellationToken cancellationToken = default) =>
        GetFixtureOriginAsync(deviceSourceId);

    public ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(string deviceSourceId, CancellationToken cancellationToken = default) =>
        GetFixtureIngestAsync(deviceSourceId);

    private ValueTask<CameraWebRtcOpening> OpenFixtureWebRtcAsync(string deviceSourceId, ICameraSignalSink sink)
    {
        Probe($"webrtc-open:{deviceSourceId}");
        switch (Setting("webrtc", ""))
        {
            case "throw":
                throw new InvalidOperationException("webrtc refused");
            case "wait":
                WaitForFile(_config["camera-gate"]);
                break;
            case "open":
                return ValueTask.FromResult(CameraWebRtcOpening.Open(new FixtureWebRtcSession(this, sink)));
        }

        return ValueTask.FromResult(CameraWebRtcOpening.NotSupported);
    }

    private ValueTask<bool> CanFixtureNegotiateAsync(string deviceSourceId)
    {
        Probe($"webrtc-can:{deviceSourceId}");
        return ValueTask.FromResult(Setting("webrtc-can", "true") == "true");
    }

    private ValueTask<CameraMediaOrigin?> GetFixtureOriginAsync(string deviceSourceId)
    {
        Probe($"origin:{deviceSourceId}");
        switch (Setting("origin", ""))
        {
            case "throw":
                throw new InvalidOperationException("origin refused");
            case "wait":
                WaitForFile(_config["camera-gate"]);
                break;
            case "set":
                return ValueTask.FromResult<CameraMediaOrigin?>(new CameraMediaOrigin(new Uri("http://192.0.2.9:1984/"), "/snapshot.jpg", "/stream.mp4"));
            case "full":
                return ValueTask.FromResult<CameraMediaOrigin?>(new CameraMediaOrigin(
                    new Uri("http://user:origin-secret@192.0.2.9:1984/base/"),
                    "/snapshot.jpg?src=" + deviceSourceId,
                    "/stream.mp4",
                    new Dictionary<string, string> { ["x-token"] = "header-secret", ["accept"] = "image/jpeg" })
                {
                    EventSnapshotPathTemplate = "/events/{eventId}/snapshot.jpg",
                    EventClipPathTemplate = "/events/{eventId}/clip.mp4",
                });
            case "relative":
                return ValueTask.FromResult<CameraMediaOrigin?>(new CameraMediaOrigin(new Uri("not-absolute/base", UriKind.Relative), "/snapshot.jpg", null));
        }

        return ValueTask.FromResult<CameraMediaOrigin?>(null);
    }

    private ValueTask<CameraPlaneIngest?> GetFixtureIngestAsync(string deviceSourceId)
    {
        Probe($"plane-ingest:{deviceSourceId}");
        switch (Setting("plane-ingest", ""))
        {
            case "throw":
                throw new InvalidOperationException("plane ingest refused");
            case "wait":
                WaitForFile(_config["camera-gate"]);
                break;
            case "pull":
                return ValueTask.FromResult<CameraPlaneIngest?>(CameraPlaneIngest.Pull(new Uri("rtsp://192.0.2.9:554/live"), "viewer", "fixture-secret"));
            case "pull-relative":
                return ValueTask.FromResult<CameraPlaneIngest?>(CameraPlaneIngest.Pull(new Uri("not-absolute/live", UriKind.Relative)));
            case "pull-anonymous":
                return ValueTask.FromResult<CameraPlaneIngest?>(CameraPlaneIngest.Pull(new Uri("rtsp://192.0.2.9:554/anonymous")));
            case "host-negotiated":
                return ValueTask.FromResult<CameraPlaneIngest?>(CameraPlaneIngest.HostNegotiated);
        }

        return ValueTask.FromResult<CameraPlaneIngest?>(null);
    }

    private sealed class FixtureWebRtcSession(PoolFixturePlugin owner, ICameraSignalSink sink) : ICameraWebRtcSession
    {
        public ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default)
        {
            owner.Probe($"webrtc-signal:{signal.Kind}");
            return signal.Kind == CameraSignalKind.Offer
                ? sink.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Sdp: "fixture-answer"), cancellationToken)
                : ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            owner.Probe("webrtc-disposed");
            return ValueTask.CompletedTask;
        }
    }
}
