using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.IntegrationTests.Fixtures;

/// <summary>A live plugin instance that negotiates, so a test can drive the whole signalling seam —
/// controller, opener, relay, socket — with a camera it plays itself.</summary>
internal sealed class FakeWebRtcCameraPlugin : IReevePlugin, ICameraWebRtcSource
{
    /// <summary>False to answer as a plugin whose device has no WebRTC.</summary>
    public bool Negotiates { get; set; } = true;

    /// <summary>The session the last call opened, or null if none was opened.</summary>
    public FakeWebRtcSession? Session { get; private set; }

    public ValueTask<CameraWebRtcOpening> OpenWebRtcSessionAsync(
        string deviceSourceId,
        CameraWebRtcSessionOptions options,
        ICameraSignalSink sink,
        CancellationToken cancellationToken = default)
    {
        if (!Negotiates)
        {
            return ValueTask.FromResult(CameraWebRtcOpening.Refused(
                CameraEndReason.Busy, "The camera is already streaming to someone else"));
        }

        Session = new FakeWebRtcSession(sink);
        return ValueTask.FromResult(CameraWebRtcOpening.Open(Session));
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth() =>
        new(PluginHealthStatus.Healthy, "Fake WebRTC camera plugin.", DateTimeOffset.UtcNow);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>One negotiation, with the camera's side played by the test.</summary>
internal sealed class FakeWebRtcSession(ICameraSignalSink sink) : ICameraWebRtcSession
{
    private readonly List<CameraSignal> received = [];

    /// <summary>Everything the viewer sent, in order.</summary>
    public IReadOnlyList<CameraSignal> Received
    {
        get
        {
            lock (received)
            {
                return [.. received];
            }
        }
    }

    public bool Disposed { get; private set; }

    /// <summary>Raises a signal the way the camera does.</summary>
    public ValueTask RaiseAsync(CameraSignal signal) => sink.RaiseAsync(signal, CancellationToken.None);

    public ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default)
    {
        lock (received)
        {
            received.Add(signal);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
