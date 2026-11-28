namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed record MediaPlaneCameraIdentity(
    Guid DeviceId,
    Guid PluginInstanceId,
    string DeviceSourceId,
    string DeviceName);

public sealed class MediaPlanePathDirectory
{
    private readonly IReadOnlyDictionary<string, MediaPlaneCameraIdentity> byPath;

    private MediaPlanePathDirectory(IReadOnlyDictionary<string, MediaPlaneCameraIdentity> byPath) =>
        this.byPath = byPath;

    public static MediaPlanePathDirectory Of(IReadOnlyList<MediaPlaneCameraIdentity> cameras)
    {
        var byPath = new Dictionary<string, MediaPlaneCameraIdentity>(StringComparer.Ordinal);
        foreach (var camera in cameras)
        {
            byPath[MediaPlanePathNames.For(camera.PluginInstanceId, camera.DeviceSourceId)] = camera;
        }

        return new MediaPlanePathDirectory(byPath);
    }

    public MediaPlaneCameraIdentity? Find(string path) => byPath.GetValueOrDefault(path);
}
