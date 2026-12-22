using Reeve.Contracts;
using Reeve.Contracts.Automations;

namespace Reeve.Application.Notifications;

public interface IUserNotificationStore
{
    Task<long> AddAsync(Guid userId, string title, string message, string level, CameraNotificationMedia? cameraMedia,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UserNotificationResponse>> ReadAsync(Guid userId, long afterId, int limit,
        CancellationToken cancellationToken = default);

    Task<long> LatestIdAsync(Guid userId, CancellationToken cancellationToken = default);
}
