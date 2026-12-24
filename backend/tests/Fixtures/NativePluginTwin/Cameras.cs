using Reeve.PluginAbstractions.Cameras;

namespace NativePluginTwin;

public sealed partial class TwinPlugin : ICameraMediaSource, ICameraPlaneIngestSource, ICameraWebRtcSource
{
    private ICameraSignalSink? lastViewer;

    public ValueTask<CameraMediaOrigin?> GetMediaOriginAsync(string deviceSourceId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(deviceSourceId == "door"
            ? new CameraMediaOrigin(new Uri("https://camera.example:8080/"), "/snapshot.jpg", null, new Dictionary<string, string> { ["x-key"] = "1" })
            {
                EventClipPathTemplate = "/clips/{eventId}.mp4",
            }
            : null);

    public ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(string deviceSourceId, CancellationToken cancellationToken = default) => deviceSourceId switch
    {
        "locked" => new(CameraPlaneIngest.Pull(new Uri("rtsp://camera.example:554/live?x=1"), "viewer", "p@ss")),
        "open" => new(CameraPlaneIngest.Pull(new Uri("rtsp://camera.example/open"))),
        "negotiated" => new(CameraPlaneIngest.HostNegotiated),
        "broken" => throw new InvalidOperationException("The camera is broken."),
        _ => new((CameraPlaneIngest?)null),
    };

    public ValueTask<bool> CanNegotiateAsync(string deviceSourceId, CancellationToken cancellationToken = default) => deviceSourceId switch
    {
        "broken" => throw new InvalidOperationException("The camera is broken."),
        _ => new(deviceSourceId == "door"),
    };

    public async ValueTask<CameraWebRtcOpening> OpenWebRtcSessionAsync(string deviceSourceId, CameraWebRtcSessionOptions options, ICameraSignalSink sink, CancellationToken cancellationToken = default)
    {
        switch (deviceSourceId)
        {
            case "wordy":
                return CameraWebRtcOpening.Refused(CameraEndReason.Busy, new string('x', 100_000));
            case "unsupported":
                return CameraWebRtcOpening.NotSupported;
            case "broken":
                throw new InvalidOperationException("The camera is broken.");
            case "early":
                await sink.RaiseAsync(new CameraSignal(CameraSignalKind.Offer, Sdp: "v=0 early"), cancellationToken);
                await sink.RaiseAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "candidate:1", SdpMid: "0", SdpMLineIndex: 0), cancellationToken);
                break;
            case "slow":
                await TellAsync("opening");
                break;
            case var refused when refused.StartsWith("refuse:", StringComparison.Ordinal):
                return CameraWebRtcOpening.Refused(Enum.Parse<CameraEndReason>(refused["refuse:".Length..]), "Ask the camera.");
        }

        lastViewer = sink;
        return CameraWebRtcOpening.Open(new Session(this, sink));
    }

    private Task TellAsync(string code) =>
        host.DeviceEvents.DeviceRemovedAsync(code, CancellationToken.None);

    private sealed class Session(TwinPlugin plugin, ICameraSignalSink sink) : ICameraWebRtcSession
    {
        public async ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default)
        {
            switch (signal.Reason)
            {
                case "broken":
                    throw new InvalidOperationException("The camera is broken.");
                case "burst":
                    await Task.WhenAll(Enumerable.Range(0, 50).Select(number =>
                        sink.RaiseAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: $"candidate:{number}"), cancellationToken).AsTask()));
                    break;
                case "stray":
                    break;
                default:
                    await sink.RaiseAsync(signal, cancellationToken);
                    break;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await sink.RaiseAsync(new CameraSignal(CameraSignalKind.End, Reason: "after the close"));
            await plugin.TellAsync("closed");
        }
    }
}
