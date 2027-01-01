using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.IntegrationTests.Workflows;

internal static class StoredRuns
{
    public static async Task QueueAsync(this WorkflowDbContext database, MachineRunAdmission admission)
    {
        var startKind = (int)admission.StartKind;
        var traceMode = (int)admission.TraceMode;
        var rootVersion = admission.PinnedVersions.Where(pin => pin.WorkflowId == admission.WorkflowId)
            .Select(pin => (Guid?)pin.VersionId).FirstOrDefault();
        var pinnedWorkflows = admission.PinnedVersions.Select(pin => pin.WorkflowId).ToArray();
        var pinnedVersions = admission.PinnedVersions.Select(pin => pin.VersionId).ToArray();
        await database.Database.ExecuteSqlAsync($"""
            INSERT INTO automation.machine_runs
                (execution_id, workflow_id, state, revision, image, history_cursor, owner_user_id, automation_id, start_kind,
                 trace_mode, record_log_entries, admitted_at, updated_at, pinned_workflow_ids, pinned_version_ids, root_version_id)
            VALUES
                ({admission.ExecutionId}, {admission.WorkflowId}, 'Queued', 1, {admission.Image}, {admission.HistoryCursorJson},
                 {admission.OwnerUserId}, {admission.AutomationId}, {startKind}, {traceMode}, {admission.RecordLogEntries},
                 {admission.AdmittedAt.ToUniversalTime()}, {admission.AdmittedAt.ToUniversalTime()}, {pinnedWorkflows},
                 {pinnedVersions}, {rootVersion})
            """);
    }

    public static async Task QueueAsync(this IServiceProvider services, MachineRunAdmission admission)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().QueueAsync(admission);
    }
}
