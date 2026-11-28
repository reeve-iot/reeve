using Reeve.Application.Cameras;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Cameras;

public sealed record CameraMediaRoute(
    Guid PluginInstanceId, string ExternalId, DeviceType DeviceType, CameraStillWithholding? StillWithheldBy = null)
{
    public DateTimeOffset? ViewEndsAtUtc { get; init; }
}

public interface ICameraMediaAccess
{
    Task<CameraMediaRoute?> ResolveAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken);
}
