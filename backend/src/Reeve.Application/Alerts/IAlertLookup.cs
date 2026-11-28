using Reeve.Domain.Alerts;

namespace Reeve.Application.Alerts;

public interface IAlertLookup
{
    Task<AlertRecord?> FindAsync(string fingerprint, CancellationToken cancellationToken = default);

    Task<AlertRecord?> FindAsync(Guid alertId, CancellationToken cancellationToken = default);
}
