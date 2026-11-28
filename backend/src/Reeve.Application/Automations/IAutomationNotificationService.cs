using Reeve.Contracts.Automations;

namespace Reeve.Application.Automations;

public interface IAutomationNotificationService
{
    Task SendNotificationAsync(
        Guid userId,
        string title,
        string message,
        string? level,
        CameraNotificationMedia? cameraMedia,
        CancellationToken cancellationToken = default);
}
