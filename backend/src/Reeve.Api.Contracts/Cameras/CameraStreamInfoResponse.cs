namespace Reeve.Contracts.Cameras;

/// <summary>Which media transports a camera offers, as backend-relative URLs.</summary>
public sealed record CameraStreamInfoResponse(
    string? Snapshot,
    string? Mse,
    int MaxViewers,
    string? Socket = null,
    string? WebRtc = null);
