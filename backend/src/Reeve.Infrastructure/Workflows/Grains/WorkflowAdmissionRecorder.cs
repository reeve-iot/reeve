#pragma warning disable RWMACHINE001

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowAdmissionRecorder(
    IServiceScopeFactory scopes,
    IWorkflowMetrics metrics,
    ILogger<WorkflowAdmissionRecorder> logger)
{
    public async Task RecordAsync(Guid workflowId, MachineWorkflowActions actions)
    {
        var needingSettings = new List<MachineWorkflowAudit>();
        foreach (var audit in actions.Audit)
        {
            switch (audit)
            {
                case MachineWorkflowAudit.Queued:
                    Count(workflowId, nameof(WorkflowMode.Queued), WorkflowAdmissionOutcomes.Queued);
                    break;
                case MachineWorkflowAudit.RestartPending:
                    Count(workflowId, nameof(WorkflowMode.Restart), WorkflowAdmissionOutcomes.Restarted);
                    break;
                case MachineWorkflowAudit.Refused:
                    needingSettings.Add(audit);
                    break;
                case MachineWorkflowAudit.Granted granted:
                    CountGranted(workflowId, granted);
                    needingSettings.Add(audit);
                    break;
                case MachineWorkflowAudit.StoodAside aside:
                    CountStoodAside(workflowId, aside);
                    needingSettings.Add(audit);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown workflow audit {audit}.");
            }
        }

        if (needingSettings.Count > 0)
        {
            await RecordWithSettingsAsync(workflowId, needingSettings);
        }
    }

    private async Task RecordWithSettingsAsync(Guid workflowId, IReadOnlyList<MachineWorkflowAudit> audits)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (await SettingsAsync(scope.ServiceProvider, workflowId) is not { } settings)
        {
            return;
        }

        foreach (var audit in audits)
        {
            switch (audit)
            {
                case MachineWorkflowAudit.Refused refused:
                    await RecordRefusalAsync(scope.ServiceProvider, workflowId, settings, refused);
                    break;
                case MachineWorkflowAudit.Granted granted:
                    await RecordGrantedAsync(scope.ServiceProvider, workflowId, settings, granted);
                    break;
                case MachineWorkflowAudit.StoodAside aside:
                    await AuditAsync(
                        scope.ServiceProvider, workflowId, settings,
                        WorkflowAuditEventKinds.RunSkipped, WorkflowAdmissionOutcomes.Skipped, aside.Reason);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown workflow audit {audit}.");
            }
        }
    }

    private void CountGranted(Guid workflowId, MachineWorkflowAudit.Granted granted)
    {
        CountStarted(workflowId);
        switch (granted.From)
        {
            case MachineRunState.RestartPending:
                Count(workflowId, nameof(WorkflowMode.Restart), WorkflowAdmissionOutcomes.Started);
                break;
            case MachineRunState.Admitted or MachineRunState.Queued:
                break;
            default:
                throw new InvalidOperationException($"Unknown granted run state {granted.From}.");
        }
    }

    private void CountStoodAside(Guid workflowId, MachineWorkflowAudit.StoodAside aside)
    {
        const string mode = nameof(WorkflowMode.Restart);
        Count(workflowId, mode, WorkflowAdmissionOutcomes.Skipped);
        LogRunNotStarted(logger, workflowId, aside.Row.ExecutionId, mode, WorkflowAdmissionOutcomes.Skipped, aside.Reason);
    }

    private async Task RecordGrantedAsync(
        IServiceProvider services, Guid workflowId, Settings settings, MachineWorkflowAudit.Granted granted)
    {
        switch (granted.From)
        {
            case MachineRunState.Admitted:
                Count(workflowId, settings.Mode.ToString(), WorkflowAdmissionOutcomes.Started);
                break;
            case MachineRunState.Queued:
                await AuditAsync(
                    services, workflowId, settings,
                    WorkflowAuditEventKinds.RunQueued, WorkflowAdmissionOutcomes.Queued, "queued_then_started");
                break;
            case MachineRunState.RestartPending:
                await AuditAsync(
                    services, workflowId, settings,
                    WorkflowAuditEventKinds.RunRestarted, WorkflowAdmissionOutcomes.Restarted, "restart_mode_supersession");
                break;
            default:
                throw new InvalidOperationException($"Unknown granted run state {granted.From}.");
        }
    }

    private async Task<Settings?> SettingsAsync(IServiceProvider services, Guid workflowId)
    {
        try
        {
            var settings = await services.GetRequiredService<WorkflowDbContext>().Workflows.AsNoTracking()
                .Where(workflow => workflow.Id == workflowId)
                .Select(workflow => new Settings(
                    workflow.Mode, workflow.MaxConcurrentRuns, workflow.MaxQueuedRuns, workflow.OverflowBehavior))
                .SingleOrDefaultAsync();
            if (settings is null)
            {
                LogSettingsMissing(logger, workflowId);
            }

            return settings;
        }
        catch (Exception exception)
        {
            LogSettingsUnread(logger, exception, workflowId);
            return null;
        }
    }

    private async Task RecordRefusalAsync(
        IServiceProvider services, Guid workflowId, Settings settings, MachineWorkflowAudit.Refused refused)
    {
        var mode = settings.Mode.ToString();
        var outcome = WorkflowRefusals.OutcomeOf(refused.Refusal);
        Count(workflowId, mode, outcome);
        var (kind, reason) = refused.Refusal switch
        {
            MachineRunRefusal.Skipped => (WorkflowAuditEventKinds.RunSkipped, refused.Reason),
            MachineRunRefusal.Dropped => (WorkflowAuditEventKinds.RunDropped, refused.Reason),
            MachineRunRefusal.Errored => (
                WorkflowAuditEventKinds.RunDropped,
                $"Workflow '{workflowId}' rejected trigger in {mode} mode: {refused.Reason}. "
                + "Increase MaxConcurrentRuns/MaxQueuedRuns or change OverflowBehavior to Drop or Log."),
            _ => throw new InvalidOperationException($"Unknown run refusal {refused.Refusal}."),
        };
        if (refused.Refusal != MachineRunRefusal.Errored)
        {
            LogRunNotStarted(logger, workflowId, refused.Row.ExecutionId, mode, outcome, refused.Reason);
        }

        if (refused.Refusal == MachineRunRefusal.Dropped && settings.OverflowBehavior == WorkflowOverflowBehavior.Log)
        {
            LogDroppedOnOverflow(logger, workflowId, mode, refused.Reason);
        }

        await AuditAsync(services, workflowId, settings, kind, outcome, reason);
    }

    private void Count(Guid workflowId, string mode, string outcome)
    {
        try
        {
            metrics.RecordSupersession(workflowId, mode, outcome);
        }
        catch (Exception exception)
        {
            LogOutcomeNotCounted(logger, exception, workflowId, mode, outcome);
        }
    }

    private void CountStarted(Guid workflowId)
    {
        try
        {
            metrics.RecordExecutionStarted();
        }
        catch (Exception exception)
        {
            LogStartNotCounted(logger, exception, workflowId);
        }
    }

    private async Task AuditAsync(
        IServiceProvider services, Guid workflowId, Settings settings, string kind, string outcome, string reason)
    {
        try
        {
            await services.GetRequiredService<IWorkflowAuditSink>().WriteAsync(new WorkflowAuditEvent(
                Kind: kind,
                ActorId: null,
                SubjectId: workflowId,
                Data: new
                {
                    settings.Mode,
                    settings.MaxConcurrentRuns,
                    settings.MaxQueuedRuns,
                    OverflowBehavior = settings.OverflowBehavior.ToString(),
                    Outcome = outcome,
                    Reason = reason,
                }));
        }
        catch (Exception exception)
        {
            LogAuditNotWritten(logger, exception, kind, workflowId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} is not stored: what was decided about its runs is not fully counted or audited.")]
    private static partial void LogSettingsMissing(ILogger logger, Guid workflowId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} could not be read: what was decided about its runs is not fully counted or audited; the decision itself stands.")]
    private static partial void LogSettingsUnread(ILogger logger, Exception exception, Guid workflowId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workflow {WorkflowId} run {ExecutionId} not started: mode={Mode} outcome={Outcome} reason={Reason}")]
    private static partial void LogRunNotStarted(ILogger logger, Guid workflowId, Guid executionId, string mode, string outcome, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} dropped a trigger in {Mode} mode (overflow=Log, reason={Reason}).")]
    private static partial void LogDroppedOnOverflow(ILogger logger, Guid workflowId, string mode, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId}: the admission outcome {Mode}/{Outcome} could not be counted.")]
    private static partial void LogOutcomeNotCounted(ILogger logger, Exception exception, Guid workflowId, string mode, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId}: a started run could not be counted.")]
    private static partial void LogStartNotCounted(ILogger logger, Exception exception, Guid workflowId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to write the {Kind} admission audit for workflow {WorkflowId}; the decision itself stands.")]
    private static partial void LogAuditNotWritten(ILogger logger, Exception exception, string kind, Guid workflowId);

    private sealed record Settings(
        WorkflowMode Mode, int MaxConcurrentRuns, int MaxQueuedRuns, WorkflowOverflowBehavior OverflowBehavior);
}
