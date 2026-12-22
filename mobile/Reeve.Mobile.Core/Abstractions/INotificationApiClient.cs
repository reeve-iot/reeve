using Reeve.Contracts;

namespace Reeve.Mobile.Core.Abstractions;

public interface INotificationApiClient
{
    Task<UserNotificationListResponse> GetAfterAsync(long? after, CancellationToken cancellationToken = default);
}
