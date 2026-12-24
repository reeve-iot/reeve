using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class LocationSharingController : ILocationSharingController
{
    public const string DisclosureTitle = "Share this phone's location?";

    public const string DisclosureMessage =
        "Reeve collects location data to show who is home and to run automations when you arrive or leave, even when "
        + "the app is closed or not in use.\n\nThis phone sends its location to your own Reeve server, which keeps it "
        + "for 30 days. You and the household members allowed to view locations can see it.\n\nYou can turn this off in "
        + "Settings at any time.";

    public const string DisclosureAccept = "Share location";

    public const string DisclosureDecline = "Not now";

    private readonly ISettingsService settingsService;
    private readonly ILocationPermissionService locationPermissionService;
    private readonly ILocationReportingHost host;
    private readonly IBackgroundServiceCoordinator coordinator;
    private readonly ISessionService sessionService;
    private readonly IDialogService dialogService;

    private bool stopped;
    private int asking;

    public LocationSharingController(
        ISettingsService settingsService,
        ILocationPermissionService locationPermissionService,
        ILocationReportingHost host,
        IBackgroundServiceCoordinator coordinator,
        ISessionService sessionService,
        IDialogService dialogService)
    {
        this.settingsService = settingsService;
        this.locationPermissionService = locationPermissionService;
        this.host = host;
        this.coordinator = coordinator;
        this.sessionService = sessionService;
        this.dialogService = dialogService;
        sessionService.SessionChanged += (_, _) => _ = ApplyAsync(CancellationToken.None);
    }

    public async Task ApplyAsync(CancellationToken cancellationToken)
    {
        var choice = await settingsService.GetShareLocationChoiceAsync(cancellationToken);
        if (choice is null && sessionService.IsAuthenticated && Volatile.Read(ref asking) == 0)
        {
            await SetSharingEnabledAsync(true, cancellationToken);
            return;
        }

        await ApplyAsync(choice ?? false, cancellationToken);
    }

    public async Task<bool> SetSharingEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        if (enabled)
        {
            if (Interlocked.Exchange(ref asking, 1) == 1)
            {
                return false;
            }

            try
            {
                enabled = await AskAsync(cancellationToken);
                await settingsService.SetShareLocationEnabledAsync(enabled, cancellationToken);
            }
            finally
            {
                Volatile.Write(ref asking, 0);
            }
        }
        else
        {
            await settingsService.SetShareLocationEnabledAsync(false, cancellationToken);
        }

        await ApplyAsync(enabled, cancellationToken);
        return enabled;
    }

    public Task<bool> CanReadLocationAsync(CancellationToken cancellationToken) =>
        locationPermissionService.HasFineLocationPermissionAsync(cancellationToken);

    private async Task<bool> AskAsync(CancellationToken cancellationToken) =>
        await dialogService.DisplayConfirmAsync(DisclosureTitle, DisclosureMessage, DisclosureAccept, DisclosureDecline)
        && (await locationPermissionService.HasFineLocationPermissionAsync(cancellationToken)
            || await locationPermissionService.RequestLocationPermissionsAsync(cancellationToken));

    private async Task ApplyAsync(bool enabled, CancellationToken cancellationToken)
    {
        if (!enabled)
        {
            if (!stopped)
            {
                stopped = true;
                host.StopPolling();
            }
        }
        else if (!host.IsPolling && await locationPermissionService.HasFineLocationPermissionAsync(cancellationToken))
        {
            stopped = false;
            host.StartPolling();
        }

        await coordinator.ApplyAsync(cancellationToken);
    }
}
