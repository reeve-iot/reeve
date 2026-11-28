using Reeve.Contracts.Automations;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class AutomationNotificationPresenter
{
    private readonly IDeviceUpdatesClient deviceUpdatesClient;
    private readonly INotificationPermissionService permissionService;
    private readonly ILocalNotifier notifier;
    private bool subscribed;
    private bool permissionHeld;
    private bool requestInFlight;

    public AutomationNotificationPresenter(
        IDeviceUpdatesClient deviceUpdatesClient,
        INotificationPermissionService permissionService,
        ILocalNotifier notifier)
    {
        this.deviceUpdatesClient = deviceUpdatesClient;
        this.permissionService = permissionService;
        this.notifier = notifier;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (!subscribed)
        {
            subscribed = true;
            deviceUpdatesClient.AutomationNotificationReceived += OnNotificationReceived;
        }

        if (permissionHeld || requestInFlight)
        {
            return;
        }

        requestInFlight = true;
        try
        {
            if (await permissionService.HasPermissionAsync(cancellationToken).ConfigureAwait(false))
            {
                permissionHeld = true;
                return;
            }

            permissionHeld = await permissionService.RequestPermissionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AutomationNotificationPresenter: permission request failed — {ex.Message}");
        }
        finally
        {
            requestInFlight = false;
        }
    }

    private static LocalNotificationImportance ImportanceFor(string? level) =>
        (level ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "error" => LocalNotificationImportance.High,
            "warning" => LocalNotificationImportance.High,
            "success" => LocalNotificationImportance.Low,
            _ => LocalNotificationImportance.Default,
        };

    private void OnNotificationReceived(AutomationNotificationEvent frame)
    {
        var title = (frame.Title ?? string.Empty).Trim();
        var message = (frame.Message ?? string.Empty).Trim();

        if (title.Length == 0 && message.Length == 0)
        {
            return;
        }

        notifier.Show(title, message, ImportanceFor(frame.Level));
    }
}
