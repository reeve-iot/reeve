using Reeve.Application.Alerts;

namespace Reeve.Infrastructure.Alerts;

internal sealed class NoAlertChangeNotifier : IAlertChangeNotifier
{
    public Task NotifyAsync(AlertChange change, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
