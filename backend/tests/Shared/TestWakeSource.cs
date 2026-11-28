using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Tests.Shared;

public static class TestWakeSource
{
    public static ReeveWorkflowWakeSource Over(params WorkflowParkedWait[] parked) =>
        Over(NullLogger<ReeveWorkflowWakeSource>.Instance, parked);

    public static ReeveWorkflowWakeSource Over(ILogger<ReeveWorkflowWakeSource> logger, params WorkflowParkedWait[] parked) =>
        new(new ParkedWaits(parked), logger);

    public static ReeveWorkflowWakeSource Failing() =>
        new(new FailingScan(), NullLogger<ReeveWorkflowWakeSource>.Instance);

    private sealed class FailingScan : IWorkflowSuspensionResumeStore
    {
        public Task<WorkflowParkedWaitScan> ScanParkedWaitsAsync(
            WorkflowSuspensionScanCursor after, int limit, IReadOnlyCollection<WorkflowSuspensionKind>? kinds,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("the scan failed");

        public Task<WorkflowSuspensionScan> ScanAsync(int afterPosition, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ResumeContext?> TryResolveAsync(
            Guid suspensionId, WorkflowSuspensionStatus status, string outcomeJson, DateTimeOffset resolvedAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> ReleaseAsync(
            Guid suspensionId, WorkflowSuspensionStatus takenAs, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ParkedWaits(IReadOnlyList<WorkflowParkedWait> parked) : IWorkflowSuspensionResumeStore
    {
        public Task<WorkflowParkedWaitScan> ScanParkedWaitsAsync(
            WorkflowSuspensionScanCursor after, int limit, IReadOnlyCollection<WorkflowSuspensionKind>? kinds,
            CancellationToken cancellationToken) =>
            Task.FromResult(new WorkflowParkedWaitScan(parked, WorkflowSuspensionScanCursor.Start));

        public Task<WorkflowSuspensionScan> ScanAsync(int afterPosition, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ResumeContext?> TryResolveAsync(
            Guid suspensionId, WorkflowSuspensionStatus status, string outcomeJson, DateTimeOffset resolvedAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> ReleaseAsync(
            Guid suspensionId, WorkflowSuspensionStatus takenAs, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
