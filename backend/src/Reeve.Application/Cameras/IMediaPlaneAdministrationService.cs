using Reeve.Contracts;

namespace Reeve.Application.Cameras;

public interface IMediaPlaneAdministrationService
{
    Task<MediaPlaneStatusResponse> GetStatusAsync(Guid actorUserId, CancellationToken cancellationToken);

    Task<MediaPlaneCamerasResponse> GetCamerasAsync(Guid actorUserId, CancellationToken cancellationToken);

    Task<MediaPlaneHardwareResponse> GetHardwareAsync(
        Guid actorUserId, bool refresh, CancellationToken cancellationToken);

    Task<MediaPlaneViewerStatsResponse> GetViewerStatsAsync(
        Guid actorUserId, string window, CancellationToken cancellationToken);

    Task<MediaPlaneStatusResponse> UpdateSwitchesAsync(
        Guid actorUserId, UpdateMediaPlaneSwitchesRequest request, CancellationToken cancellationToken);
}

public static class MediaPlaneViewerStatsWindows
{
    public const string Default = "24h";

    public static readonly IReadOnlyList<string> Names = ["24h", "30d"];

    public static bool TryResolve(string? window, out TimeSpan span)
    {
        span = window switch
        {
            "24h" => TimeSpan.FromHours(24),
            "30d" => TimeSpan.FromDays(30),
            _ => TimeSpan.Zero,
        };
        return span > TimeSpan.Zero;
    }
}
