namespace Reeve.Application.Notifications;

public sealed record NotificationSinkEntry(Guid InstanceId, string DisplayName, bool Running);

public interface INotificationSinkCatalog
{
    Task<IReadOnlyList<NotificationSinkEntry>> ListAsync(CancellationToken cancellationToken = default);
}
