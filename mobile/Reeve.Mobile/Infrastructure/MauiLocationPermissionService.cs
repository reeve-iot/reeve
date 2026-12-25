using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiLocationPermissionService : ILocationPermissionService
{
    public async Task<bool> HasFineLocationPermissionAsync(CancellationToken cancellationToken = default) =>
        await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>() == PermissionStatus.Granted;

    public async Task<bool> RequestLocationPermissionsAsync(CancellationToken cancellationToken = default) =>
        await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.LocationWhenInUse>) == PermissionStatus.Granted;
}
