namespace Reeve.Mobile.Core.Abstractions;

public interface ILocationPermissionService
{
    Task<bool> HasFineLocationPermissionAsync(CancellationToken cancellationToken = default);

    Task<bool> RequestLocationPermissionsAsync(CancellationToken cancellationToken = default);
}
