using Reeve.PluginAbstractions.Cameras;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin : ICameraWebRtcSource, ICameraMediaSource, ICameraPlaneIngestSource
{
    private const string CameraGateKey = "camera-gate";
    public ValueTask<CameraWebRtcOpening> OpenWebRtcSessionAsync(string deviceSourceId, CameraWebRtcSessionOptions options, ICameraSignalSink sink, CancellationToken cancellationToken = default) =>
        OpenFixtureWebRtcAsync(deviceSourceId, sink, cancellationToken);

    public ValueTask<bool> CanNegotiateAsync(string deviceSourceId, CancellationToken cancellationToken = default) =>
        CanFixtureNegotiateAsync(deviceSourceId);

    public ValueTask<CameraMediaOrigin?> GetMediaOriginAsync(string deviceSourceId, CancellationToken cancellationToken = default) =>
        GetFixtureOriginAsync(deviceSourceId);

    public ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(string deviceSourceId, CancellationToken cancellationToken = default) =>
        GetFixtureIngestAsync(deviceSourceId);

    private async ValueTask<CameraWebRtcOpening> OpenFixtureWebRtcAsync(string deviceSourceId, ICameraSignalSink sink, CancellationToken cancellationToken)
    {
        Probe($"webrtc-open:{deviceSourceId}");
        switch (Setting("webrtc", ""))
        {
            case ThrowSetting:
                throw new InvalidOperationException("webrtc refused");
            case "wait":
                WaitForFile(_config[CameraGateKey]);
                break;
            case "open":
                return await OpenFixtureSessionAsync(deviceSourceId, sink, cancellationToken);
        }

        return CameraWebRtcOpening.NotSupported;
    }

    private async ValueTask<CameraWebRtcOpening> OpenFixtureSessionAsync(string deviceSourceId, ICameraSignalSink sink, CancellationToken cancellationToken)
    {
        switch (deviceSourceId)
        {
            case "inside":
                await RaiseFixtureAsync(sink, FullFixtureSignal(), "inside");
                break;
            case "burst":
                _ = Task.Run(() => RaiseBurstAsync(sink, 20), CancellationToken.None);
                break;
            case "refuse":
                await RaiseFixtureAsync(sink, new CameraSignal(CameraSignalKind.Candidate, Candidate: "refused-candidate"), "refuse");
                return CameraWebRtcOpening.Refused(CameraEndReason.Busy, "device busy detail");
            case "raise-throw":
                await RaiseFixtureAsync(sink, new CameraSignal(CameraSignalKind.Candidate, Candidate: "thrown-candidate"), "raise-throw");
                throw new InvalidOperationException("webrtc refused after raise");
            case "gated":
                while (!cancellationToken.IsCancellationRequested)
                {
                    Thread.Sleep(5);
                }

                Probe("webrtc-saw-cancel");
                WaitForFile(_config[CameraGateKey]);
                break;
        }

        return CameraWebRtcOpening.Open(new FixtureWebRtcSession(this, sink, deviceSourceId));
    }

    private async Task RaiseBurstAsync(ICameraSignalSink sink, int count)
    {
        var raises = new List<ValueTask>();
        for (var index = 0; index < count; index++)
        {
            raises.Add(sink.RaiseAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: $"c{index}"), CancellationToken.None));
        }

        foreach (var raise in raises)
        {
            await raise;
        }

        Probe("webrtc-burst-raised");
    }

    private async Task RaiseFixtureAsync(ICameraSignalSink sink, CameraSignal signal, string label)
    {
        try
        {
            await sink.RaiseAsync(signal, CancellationToken.None);
            Probe($"webrtc-raised:{label}");
        }
        catch (Exception exception)
        {
            Probe($"webrtc-raise-threw:{label}:{exception.GetType().Name}");
        }
    }

    private static CameraSignal FullFixtureSignal() =>
        new(CameraSignalKind.Candidate, "sdp-x", "candidate-x", "mid-x", 7, "reason-x", CameraEndReason.IceFailed) { Via = CameraAnswerVia.Camera };

    private ValueTask<bool> CanFixtureNegotiateAsync(string deviceSourceId)
    {
        Probe($"webrtc-can:{deviceSourceId}");
        return ValueTask.FromResult(Setting("webrtc-can", "false") == "true");
    }

    private ValueTask<CameraMediaOrigin?> GetFixtureOriginAsync(string deviceSourceId)
    {
        Probe($"origin:{deviceSourceId}");
        switch (Setting("origin", ""))
        {
            case ThrowSetting:
                throw new InvalidOperationException("origin refused");
            case "wait":
                WaitForFile(_config[CameraGateKey]);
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
            case ThrowSetting:
                throw new InvalidOperationException("plane ingest refused");
            case "wait":
                WaitForFile(_config[CameraGateKey]);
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

    private sealed class FixtureWebRtcSession(PoolFixturePlugin owner, ICameraSignalSink sink, string source) : ICameraWebRtcSession
    {
        public ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default)
        {
            owner.Probe($"webrtc-signal:{source}:{signal.Kind}|{signal.Sdp}|{signal.Candidate}|{signal.SdpMid}|{signal.SdpMLineIndex}|{signal.Reason}|{signal.EndReason}|{signal.Via}");
            return signal.Kind == CameraSignalKind.Offer
                ? sink.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Sdp: "fixture-answer"), cancellationToken)
                : ValueTask.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            owner.Probe($"webrtc-disposed:{source}");
            if (source == "raise-on-dispose")
            {
                await owner.RaiseFixtureAsync(sink, new CameraSignal(CameraSignalKind.Candidate, Candidate: "late-candidate"), "dispose");
            }

            if (source == "dispose-waits")
            {
                await Task.Run(() => WaitForFile(owner._config[CameraGateKey]));
            }

            if (source.StartsWith("dispose-throws", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("webrtc dispose refused");
            }
        }
    }
}
