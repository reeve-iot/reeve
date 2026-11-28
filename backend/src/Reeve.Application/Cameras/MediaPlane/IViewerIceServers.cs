namespace Reeve.Application.Cameras.MediaPlane;

public sealed record RTCIceServer(IReadOnlyList<string> Urls);

public sealed record ViewerIceServers(IReadOnlyList<RTCIceServer> IceServers, string IceTransportPolicy)
{
    public bool IsConfigured => IceServers.Count > 0;
}

public enum ViewerIceResult
{
    Connected,
    FellBack,
    NoFallback,
}

public enum ViewerIcePair
{
    Lan,
    PublicPort,
    Stun,
    Relay,
}

public sealed record ViewerIceOutcome(ViewerIceResult Result, ViewerIcePair? Pair, bool? IceConnected);

public enum ViewerNetwork
{
    Unknown,
    Home,
    Outside,
}

public interface IViewerIceServers
{
    Task<ViewerIceServers> ForSessionAsync(Guid userId, Guid cameraId, bool isMediaPlaneSession);
}
