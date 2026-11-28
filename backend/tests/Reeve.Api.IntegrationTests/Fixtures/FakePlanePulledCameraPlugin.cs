using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.IntegrationTests.Fixtures;

/// <summary>A camera the media plane can pull and the plugin cannot negotiate at all — the case the
/// plane exists for. It implements no WebRTC interface, so anything the viewer gets came from the host.</summary>
internal sealed class FakePlanePulledCameraPlugin : IReevePlugin, ICameraPlaneIngestSource
{
    /// <summary>Null to answer as a camera with no origin the plane could pull.</summary>
    public Uri? Origin { get; set; } = new("rtsp://camera.invalid:554/front-door");

    public ValueTask<CameraPlaneIngest?> GetPlaneIngestAsync(
        string deviceSourceId,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Origin is null ? null : CameraPlaneIngest.Pull(Origin, "operator", "hunter2"));

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth() =>
        new(PluginHealthStatus.Healthy, "Fake plane-pulled camera plugin.", DateTimeOffset.UtcNow);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
