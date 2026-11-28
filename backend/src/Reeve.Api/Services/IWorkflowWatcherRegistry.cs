using System;
using System.Threading;
using System.Threading.Tasks;

namespace Reeve.Api.Services;

public interface IWorkflowWatcherRegistry
{
    Task AddAsync(Guid workflowId, string connectionId);
    Task RemoveAsync(Guid workflowId, string connectionId);
    Task RemoveConnectionAsync(string connectionId);
    bool HasWatchers(Guid workflowId);
    Task RefreshAsync(CancellationToken cancellationToken);
}
