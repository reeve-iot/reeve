using ReeveWorkflow.Debug;

namespace Reeve.Infrastructure.Automations.Seams;

internal sealed class ReeveWorkflowDebugNotifier(
    Reeve.Application.Automations.IWorkflowDebugNotifier inner) : IWorkflowDebugNotifier
{
    public Task NotifyPausedAsync(Guid sessionId, string snapshotJson, CancellationToken cancellationToken = default)
        => inner.NotifyPausedAsync(sessionId, snapshotJson, cancellationToken);

    public Task NotifyResumedAsync(Guid sessionId, CancellationToken cancellationToken = default)
        => inner.NotifyResumedAsync(sessionId, cancellationToken);

    public Task NotifySnapshotCapturedAsync(Guid sessionId, string snapshotJson, CancellationToken cancellationToken = default)
        => inner.NotifySnapshotCapturedAsync(sessionId, snapshotJson, cancellationToken);

    public Task NotifyCompletedAsync(Guid sessionId, string status, CancellationToken cancellationToken = default)
        => inner.NotifyCompletedAsync(sessionId, status, cancellationToken);
}
