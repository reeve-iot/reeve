using Reeve.Application.Automations;

namespace Reeve.Infrastructure.Automations;

internal sealed class NullWorkflowDebugNotifier : IWorkflowDebugNotifier
{
    public Task NotifyPausedAsync(Guid sessionId, string snapshotJson, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task NotifyResumedAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task NotifyCompletedAsync(Guid sessionId, string status, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task NotifySnapshotCapturedAsync(Guid sessionId, string snapshotJson, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}
