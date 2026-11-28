using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiLocationPermissionService : ILocationPermissionService
{
    private readonly IDialogService dialogService;

    public MauiLocationPermissionService(IDialogService dialogService)
    {
        this.dialogService = dialogService;
    }

    public async Task<bool> HasFineLocationPermissionAsync(CancellationToken cancellationToken = default)
    {
        var status = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>();
        return status == PermissionStatus.Granted;
    }

    public async Task<bool> RequestLocationPermissionsAsync(CancellationToken cancellationToken = default)
    {
        var foregroundStatus = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>();

        if (foregroundStatus != PermissionStatus.Granted)
        {
            if (Permissions.ShouldShowRationale<Permissions.LocationWhenInUse>())
            {
                await dialogService.DisplayAlertAsync(
                    "Location permission required",
                    "Reeve uses your location to report your presence to your home and to run location-based automations. While Share my location is on, the app sends your location to your Reeve server, also while it runs in the background. Your server keeps a history of these locations for 30 days. You and the household members allowed to view locations can see it. You can turn sharing off in Settings.",
                    "OK");
            }

            foregroundStatus = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
        }

        return foregroundStatus == PermissionStatus.Granted;
    }

    public async Task<bool> HasBackgroundLocationPermissionAsync(CancellationToken cancellationToken = default)
    {
        var status = await Permissions.CheckStatusAsync<Permissions.LocationAlways>();
        return status == PermissionStatus.Granted;
    }

    public async Task<bool> RequestBackgroundLocationPermissionAsync(CancellationToken cancellationToken = default)
    {
        if (!await HasFineLocationPermissionAsync(cancellationToken))
        {
            return false;
        }

        var status = await Permissions.RequestAsync<Permissions.LocationAlways>();
        return status == PermissionStatus.Granted;
    }
}
