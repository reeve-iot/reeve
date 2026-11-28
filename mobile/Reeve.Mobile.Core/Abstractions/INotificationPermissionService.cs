namespace Reeve.Mobile.Core.Abstractions;

public interface INotificationPermissionService
{
    Task<bool> HasPermissionAsync(CancellationToken cancellationToken = default);

    Task<bool> RequestPermissionAsync(CancellationToken cancellationToken = default);
}
