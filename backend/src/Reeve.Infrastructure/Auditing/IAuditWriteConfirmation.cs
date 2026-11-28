using Reeve.Application.Auditing;

namespace Reeve.Infrastructure.Auditing;

public interface IAuditWriteConfirmation
{
    Task<bool> TryWriteAsync(AuditEntry entry, CancellationToken cancellationToken);
}
