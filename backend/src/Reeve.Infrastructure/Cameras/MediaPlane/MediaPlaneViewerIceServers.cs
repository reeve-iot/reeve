using Microsoft.Extensions.Options;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class MediaPlaneViewerIceServers(IOptions<CameraMediaPlaneOptions> options) : IViewerIceServers
{
    public Task<ViewerIceServers> ForSessionAsync(Guid userId, Guid cameraId, bool isMediaPlaneSession)
    {
        _ = userId;
        _ = cameraId;
        var settings = options.Value;
        var configured = isMediaPlaneSession && ViewerStunUrl.IsOn(settings);
        return Task.FromResult(configured
            ? new ViewerIceServers([new RTCIceServer(ViewerStunUrl.Valid(settings))], "all")
            : new ViewerIceServers([], "all"));
    }
}
