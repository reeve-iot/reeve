using System.Globalization;
using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class AutomationNotificationPresenter
{
    public const int RememberedIds = 200;

    public static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(5);

    private readonly IDeviceUpdatesClient deviceUpdatesClient;
    private readonly INotificationPermissionService permissionService;
    private readonly ILocalNotifier notifier;
    private readonly INotificationApiClient apiClient;
    private readonly INotificationCursorStore cursorStore;
    private readonly ISessionService sessionService;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim catchUpGate = new(1, 1);
    private readonly Lock cursorGate = new();
    private bool subscribed;
    private bool permissionHeld;
    private bool requestInFlight;

    public AutomationNotificationPresenter(
        IDeviceUpdatesClient deviceUpdatesClient,
        INotificationPermissionService permissionService,
        ILocalNotifier notifier,
        INotificationApiClient apiClient,
        INotificationCursorStore cursorStore,
        ISessionService sessionService,
        TimeProvider time)
    {
        this.deviceUpdatesClient = deviceUpdatesClient;
        this.permissionService = permissionService;
        this.notifier = notifier;
        this.apiClient = apiClient;
        this.cursorStore = cursorStore;
        this.sessionService = sessionService;
        this.time = time;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (!subscribed)
        {
            subscribed = true;
            deviceUpdatesClient.AutomationNotificationReceived += OnNotificationReceived;
            deviceUpdatesClient.Resynchronised += OnResynchronised;
            sessionService.SessionChanged += OnSessionChanged;
        }

        await Task.WhenAll(EnsurePermissionAsync(cancellationToken), CatchUpAsync(cancellationToken)).ConfigureAwait(false);
    }

    private async Task EnsurePermissionAsync(CancellationToken cancellationToken)
    {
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

    private Guid? SignedInUserId => sessionService.IsAuthenticated ? sessionService.CurrentUser?.Id : null;

    private void OnResynchronised() => _ = CatchUpAsync(CancellationToken.None);

    private void OnSessionChanged(object? sender, EventArgs e) => _ = CatchUpAsync(CancellationToken.None);

    private void OnNotificationReceived(AutomationNotificationEvent frame)
    {
        if (frame.Id is { } id && SignedInUserId is { } userId && !TryRemember(userId, id))
        {
            return;
        }

        Show(frame.Title, frame.Message, frame.Level, sentAt: null);
    }

    private async Task CatchUpAsync(CancellationToken cancellationToken)
    {
        try
        {
            await catchUpGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (SignedInUserId is not { } userId)
            {
                return;
            }

            bool hasMore;
            do
            {
                var readTo = CursorOf(userId).ReadTo;
                var page = await apiClient.GetAfterAsync(readTo, cancellationToken).ConfigureAwait(false);
                hasMore = SignedInUserId == userId && ShowPage(userId, readTo, page);
            }
            while (hasMore);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AutomationNotificationPresenter: missed messages were not read — {ex.Message}");
        }
        finally
        {
            catchUpGate.Release();
        }
    }

    private bool ShowPage(Guid userId, long? readTo, UserNotificationListResponse page)
    {
        if (readTo is null)
        {
            MoveCursor(userId, page.LatestId);
            return false;
        }

        if (page.LatestId < readTo)
        {
            lock (cursorGate)
            {
                cursorStore.Save(new NotificationCursor(userId, page.LatestId, []));
            }

            return false;
        }

        foreach (var item in page.Items)
        {
            if (TryRemember(userId, item.Id))
            {
                Show(item.Title, item.Message, item.Level, item.CreatedAtUtc);
            }
        }

        if (page.Items.Count > 0)
        {
            MoveCursor(userId, page.Items[^1].Id);
        }

        return page.Items.Count >= NotificationApiClient.PageSize;
    }

    private NotificationCursor CursorOf(Guid userId)
    {
        lock (cursorGate)
        {
            return cursorStore.Load() is { } cursor && cursor.UserId == userId
                ? cursor
                : new NotificationCursor(userId, null, []);
        }
    }

    private void MoveCursor(Guid userId, long readTo)
    {
        lock (cursorGate)
        {
            cursorStore.Save(CursorOf(userId) with { ReadTo = readTo });
        }
    }

    private bool TryRemember(Guid userId, long id)
    {
        lock (cursorGate)
        {
            var cursor = CursorOf(userId);
            if (cursor.ShownIds.Contains(id))
            {
                return false;
            }

            List<long> shown = [.. cursor.ShownIds, id];
            while (shown.Count > RememberedIds && shown[0] <= cursor.ReadTo)
            {
                shown.RemoveAt(0);
            }

            cursorStore.Save(cursor with { ShownIds = shown });
            return true;
        }
    }

    private void Show(string? rawTitle, string? rawMessage, string? level, DateTimeOffset? sentAt)
    {
        var title = (rawTitle ?? string.Empty).Trim();
        var message = (rawMessage ?? string.Empty).Trim();

        if (title.Length == 0 && message.Length == 0)
        {
            return;
        }

        if (sentAt is { } instant && time.GetUtcNow() - instant > LateAfter)
        {
            var sent = $"Sent {LocalTimeText(instant)}";
            message = message.Length == 0 ? sent : $"{sent}: {message}";
        }

        notifier.Show(title, message, ImportanceFor(level));
    }

    private string LocalTimeText(DateTimeOffset instant)
    {
        var local = TimeZoneInfo.ConvertTime(instant, time.LocalTimeZone);
        var format = local.Date == time.GetLocalNow().Date ? "HH:mm" : "yyyy-MM-dd HH:mm";
        return local.ToString(format, CultureInfo.InvariantCulture);
    }
}
