using System;
using System.Threading;
using System.Threading.Tasks;

namespace Reeve.Application.Automations;

public interface IWorkflowDebugNotifier
{
    Task NotifyPausedAsync(Guid sessionId, string snapshotJson, CancellationToken cancellationToken = default);

    Task NotifyResumedAsync(Guid sessionId, CancellationToken cancellationToken = default);

    Task NotifyCompletedAsync(Guid sessionId, string status, CancellationToken cancellationToken = default);

    Task NotifySnapshotCapturedAsync(Guid sessionId, string snapshotJson, CancellationToken cancellationToken = default);
}
