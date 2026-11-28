using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.IntegrationTests.Fixtures;

/// <summary>A camera with no address the plane could dial, which negotiates instead — the Matter shape.
/// The plane offers to the host, the host offers to this, and this answers as the device would.</summary>
internal sealed class FakePlaneNegotiatedCameraPlugin : IReevePlugin, ICameraPlaneIngestSource, ICameraWebRtcSource
{
    public const string AnswerSdp =
        "v=0\r\no=- 2 2 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\na=sendonly\r\n";

    public const string CandidateAddress = "192.0.2.31";

    /// <summary>False to answer as a camera that takes the offer and never says anything back.</summary>
    public bool Answers { get; set; } = true;

    /// <summary>The negotiation the host opened, so a test can see it end.</summary>
    public FakeAnsweringSession? Session { get; private set; }

    /// <summary>What happened to this camera and in what order. The order is the point: a session ended
    /// AFTER the next offer went out would be a camera asked for a second encoder it has not got.</summary>
    public List<string> Events { get; } = [];

    public ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(
        string deviceSourceId,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<CameraPlaneIngest?>(CameraPlaneIngest.HostNegotiated);

    public ValueTask<CameraWebRtcOpening> OpenWebRtcSessionAsync(
        string deviceSourceId,
        CameraWebRtcSessionOptions options,
        ICameraSignalSink sink,
        CancellationToken cancellationToken = default)
    {
        Events.Add("open");
        Session = new FakeAnsweringSession(sink, Answers, Events);
        return ValueTask.FromResult(CameraWebRtcOpening.Open(Session));
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth() =>
        new(PluginHealthStatus.Healthy, "Fake plane-negotiated camera plugin.", DateTimeOffset.UtcNow);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>The device's side: an offer arrives, an answer and its candidates go back, separately, which
/// is how Matter delivers them.</summary>
internal sealed class FakeAnsweringSession(ICameraSignalSink sink, bool answers, List<string>? events = null)
    : ICameraWebRtcSession
{
    public bool Disposed { get; private set; }

    public async ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default)
    {
        if (signal.Kind != CameraSignalKind.Offer || !answers)
        {
            return;
        }

        events?.Add("offer");

        await sink.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, FakePlaneNegotiatedCameraPlugin.AnswerSdp), cancellationToken);
        await sink.RaiseAsync(
            new CameraSignal(
                CameraSignalKind.Candidate,
                Candidate: $"candidate:1 1 udp 2130706431 {FakePlaneNegotiatedCameraPlugin.CandidateAddress} 41000 typ host",
                SdpMid: "0"),
            cancellationToken);
        await sink.RaiseAsync(new CameraSignal(CameraSignalKind.Candidate), cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        events?.Add("dispose");
        return ValueTask.CompletedTask;
    }
}
