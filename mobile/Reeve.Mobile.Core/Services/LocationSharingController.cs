using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class LocationSharingController(
    ISettingsService settingsService,
    ILocationPermissionService locationPermissionService,
    ILocationReportingHost host,
    IBackgroundServiceCoordinator coordinator) : ILocationSharingController
{
    private bool? polling;
    private bool backgroundAccessRequested;

    public async Task ApplyAsync(CancellationToken cancellationToken)
    {
        var enabled = await settingsService.GetShareLocationEnabledAsync(cancellationToken);
        await ApplyAsync(enabled, cancellationToken);
    }

    public async Task SetSharingEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        await settingsService.SetShareLocationEnabledAsync(enabled, cancellationToken);
        await ApplyAsync(enabled, cancellationToken);
    }

    private async Task ApplyAsync(bool enabled, CancellationToken cancellationToken)
    {
        if (!enabled)
        {
            if (polling != false)
            {
                polling = false;
                host.StopPolling();
            }
        }
        else
        {
            bool? hasFineLocation = null;
            async Task<bool> HasFineLocationAsync() =>
                hasFineLocation ??= await locationPermissionService.HasFineLocationPermissionAsync(cancellationToken);

            if (polling != true)
            {
                polling = true;
                host.StartPolling();
            }
            else if (!host.IsPolling && await HasFineLocationAsync())
            {
                host.StartPolling();
            }

            if (!backgroundAccessRequested && await HasFineLocationAsync())
            {
                backgroundAccessRequested = true;
                host.RequestBackgroundAccess();
            }
        }

        await coordinator.ApplyAsync(cancellationToken);
    }
}
