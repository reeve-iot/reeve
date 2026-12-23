using Reeve.PluginAbstractions.Cameras;

namespace NativePluginTwin;

public sealed partial class TwinPlugin : ICameraMediaSource
{
    public ValueTask<CameraMediaOrigin?> GetMediaOriginAsync(string deviceSourceId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(deviceSourceId == "door"
            ? new CameraMediaOrigin(new Uri("http://camera.example:8080/"), "/snapshot.jpg", null, new Dictionary<string, string> { ["x-key"] = "1" })
            {
                EventClipPathTemplate = "/clips/{eventId}.mp4",
            }
            : null);
}
