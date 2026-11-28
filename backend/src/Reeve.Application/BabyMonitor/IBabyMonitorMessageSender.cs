using Reeve.Contracts;

namespace Reeve.Application.BabyMonitor;

public interface IBabyMonitorMessageSender
{
    Task SendAsync(Guid userId, BabyMonitorMessage message, CancellationToken cancellationToken);
}
