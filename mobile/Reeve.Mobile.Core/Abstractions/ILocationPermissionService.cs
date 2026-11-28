namespace Reeve.Mobile.Core.Abstractions;

public interface ILocationPermissionService
{
    Task<bool> HasFineLocationPermissionAsync(CancellationToken cancellationToken = default);

    Task<bool> RequestLocationPermissionsAsync(CancellationToken cancellationToken = default);

    Task<bool> HasBackgroundLocationPermissionAsync(CancellationToken cancellationToken = default);

    Task<bool> RequestBackgroundLocationPermissionAsync(CancellationToken cancellationToken = default);
}
