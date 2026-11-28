namespace Reeve.PluginAbstractions.Cameras;

/// <summary>Optional interface for a plugin whose devices carry video: the host proxies their media
/// so the plugin never serves any bytes itself.</summary>
public interface ICameraMediaSource
{
    /// <summary>Returns where the given device's media lives, or null if it has none.</summary>
    ValueTask<CameraMediaOrigin?> GetMediaOriginAsync(
        string deviceSourceId,
        CancellationToken cancellationToken = default);
}
