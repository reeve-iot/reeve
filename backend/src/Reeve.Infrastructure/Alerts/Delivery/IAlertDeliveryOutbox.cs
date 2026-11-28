using Reeve.Infrastructure.Alerts;

namespace Reeve.Infrastructure.Alerts.Delivery;

public interface IAlertDeliveryOutbox
{
    Task<IReadOnlyList<AlertDeliveryOutboxRow>> ClaimAsync(int max = 20, CancellationToken cancellationToken = default);
    Task<int?> BeginAttemptAsync(long id, Guid claimToken, CancellationToken cancellationToken = default);
    Task<bool> MarkSentAsync(long id, Guid claimToken, CancellationToken cancellationToken = default);
    Task<bool> RescheduleAsync(long id, Guid claimToken, int attempts, CancellationToken cancellationToken = default);
    Task<bool> MarkFailedAsync(long id, Guid claimToken, Exception exception, CancellationToken cancellationToken = default);
    Task<bool> MarkSkippedAsync(long id, Guid claimToken, CancellationToken cancellationToken = default);
    Task<int> PurgeCompletedAsync(CancellationToken cancellationToken = default);
}
