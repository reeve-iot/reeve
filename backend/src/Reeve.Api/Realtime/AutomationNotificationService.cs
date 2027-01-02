using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Application.Automations;
using Reeve.Application.Notifications;
using Reeve.Contracts.Automations;

namespace Reeve.Api.Realtime;

public sealed class NotificationNotStoredException(Exception innerException)
    : Exception("The notification was not sent, because it could not be stored in the database.", innerException);

public sealed partial class AutomationNotificationService(
    IHubContext<DeviceUpdatesHub> hubContext,
    IUserNotificationStore notifications,
    IOutboxKick outbox,
    ILogger<AutomationNotificationService> logger) : IAutomationNotificationService
{
    public async Task SendNotificationAsync(
        Guid userId,
        string title,
        string message,
        string? level,
        CameraNotificationMedia? cameraMedia,
        CancellationToken cancellationToken = default)
    {
        var shownLevel = level ?? "info";
        var id = await StoreAsync(userId, title, message, shownLevel, cameraMedia, cancellationToken);
        outbox.Kick();

        var frame = new AutomationNotificationEvent(title, message, shownLevel, DateTimeOffset.UtcNow)
        {
            CameraMedia = cameraMedia,
            Id = id,
        };
        try
        {
            await hubContext.Clients.Group(Reeve.Api.Hubs.InboxHubGroups.ForUser(userId)).SendAsync("notification", frame, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogNotShownLive(exception, id);
        }
    }

    private async Task<long> StoreAsync(Guid userId, string title, string message, string level,
        CameraNotificationMedia? cameraMedia, CancellationToken cancellationToken)
    {
        try
        {
            return await notifications.AddAsync(userId, title, message, level, cameraMedia, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new NotificationNotStoredException(exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Notification {NotificationId} did not reach the connected clients; they fetch it when they connect again.")]
    private partial void LogNotShownLive(Exception exception, long notificationId);
}
