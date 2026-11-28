using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.IntegrationTests.Fixtures;

/// <summary>A live plugin instance owning a camera and able to say where its media lives, so a test can drive
/// the whole seam — controller, access, resolver, proxy — against a workload it controls.</summary>
internal sealed class FakeCameraPlugin : IReevePlugin, ICameraMediaSource
{
    /// <summary>The origin returned for any device this plugin is asked about; null means "no media".</summary>
    public CameraMediaOrigin? Origin { get; set; }

    /// <summary>The device source ids this plugin was asked about, in order.</summary>
    public List<string> Asked { get; } = [];

    public ValueTask<CameraMediaOrigin?> GetMediaOriginAsync(
        string deviceSourceId, CancellationToken cancellationToken = default)
    {
        Asked.Add(deviceSourceId);
        return ValueTask.FromResult(Origin);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth() =>
        new(PluginHealthStatus.Healthy, "Fake camera plugin.", DateTimeOffset.UtcNow);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
