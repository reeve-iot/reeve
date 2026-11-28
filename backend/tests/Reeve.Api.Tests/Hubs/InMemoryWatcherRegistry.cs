using Reeve.Api.Services;

namespace Reeve.Api.Tests.Hubs;

internal sealed class InMemoryWatcherRegistry : IWorkflowWatcherRegistry
{
    private readonly object _gate = new();
    private readonly HashSet<(Guid WorkflowId, string ConnectionId)> _watches = new();

    public Task AddAsync(Guid workflowId, string connectionId)
    {
        lock (_gate) _watches.Add((workflowId, connectionId));
        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid workflowId, string connectionId)
    {
        lock (_gate) _watches.Remove((workflowId, connectionId));
        return Task.CompletedTask;
    }

    public Task RemoveConnectionAsync(string connectionId)
    {
        lock (_gate) _watches.RemoveWhere(w => w.ConnectionId == connectionId);
        return Task.CompletedTask;
    }

    public bool HasWatchers(Guid workflowId)
    {
        lock (_gate) return _watches.Any(w => w.WorkflowId == workflowId);
    }

    public Task RefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
