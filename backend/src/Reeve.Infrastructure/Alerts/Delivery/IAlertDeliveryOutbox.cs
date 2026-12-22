using Reeve.Infrastructure.Alerts;

namespace Reeve.Infrastructure.Alerts.Delivery;

public interface IAlertDeliveryOutbox
{
    Task<IReadOnlyList<AlertDeliveryOutboxRow>> ClaimAsync(IReadOnlyCollection<Guid> runningSinks, IReadOnlyCollection<Guid> busySinks,
        int maxPerSink = 20, CancellationToken cancellationToken = default);
    Task<int?> BeginAttemptAsync(long id, Guid claimToken, CancellationToken cancellationToken = default);
    Task<bool> MarkSentAsync(long id, Guid claimToken, CancellationToken cancellationToken = default);
    Task<bool> RescheduleAsync(long id, Guid claimToken, TimeSpan delay, Exception reason, CancellationToken cancellationToken = default);
    Task<bool> MarkFailedAsync(long id, Guid claimToken, string error, CancellationToken cancellationToken = default);
    Task<bool> MarkSkippedAsync(long id, Guid claimToken, CancellationToken cancellationToken = default);
    Task<Guid> RecipientAsync(long userNotificationId, CancellationToken cancellationToken = default);
    Task<int> PurgeAsync(CancellationToken cancellationToken = default);
}
