#pragma warning disable RWMACHINE001

using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed partial class WorkflowStartRefusalRecorder(
    TimeProvider time,
    ILogger<WorkflowStartRefusalRecorder> logger)
{
    public async Task<WorkflowDoesNotCompileException> DoesNotCompileAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, Guid rootVersionId,
        Guid workflowId, Guid versionId, IReadOnlyList<CompilationDiagnostic> diagnostics)
    {
        var refusal = new WorkflowDoesNotCompileException(diagnostics, workflowId, versionId);
        LogDoesNotCompile(logger, command.WorkflowId, versionId, workflowId, diagnostics[0].RuleId);
        await WriteRowAsync(
            scope, command, rootVersionId, WorkflowFailureReasons.DidNotCompile, refusal.Message,
            (row, at) => [.. diagnostics.Select(d => WorkflowStartRefusalEntries.For(row, d, workflowId, versionId, at))]);
        return refusal;
    }

    public async Task<WorkflowCompilationUnansweredException> UnansweredAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, Guid rootVersionId,
        Guid workflowId, Guid versionId, Exception fault)
    {
        var refusal = new WorkflowCompilationUnansweredException(workflowId, versionId, fault);
        LogUnanswered(logger, fault, command.WorkflowId, versionId, workflowId);
        await WriteRowAsync(
            scope, command, rootVersionId, WorkflowFailureReasons.CompilationUnanswered, refusal.Message,
            (row, at) => [WorkflowStartRefusalEntries.For(row, refusal, at)]);
        return refusal;
    }

    public Task<WorkflowStartFindingsException> FindingsAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, Guid rootVersionId,
        string reason, Guid judgedVersionId, IReadOnlyList<WorkflowValidationFinding> findings) =>
        FindingsAsync(
            scope, command, rootVersionId,
            new WorkflowStartFindingsException(command.WorkflowId, judgedVersionId, reason, findings));

    public async Task<WorkflowStartFindingsException> FindingsAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, Guid rootVersionId,
        WorkflowStartFindingsException refusal)
    {
        LogFindings(logger, command.WorkflowId, refusal.Reason, refusal.Findings[0].Code);
        await WriteRowAsync(
            scope, command, rootVersionId, refusal.Reason, refusal.Message,
            (row, at) =>
            [
                .. refusal.Findings.Select(f => WorkflowStartRefusalEntries.For(
                    row, f, command.WorkflowId, refusal.WorkflowVersionId, at)),
            ]);
        return refusal;
    }

    public async Task<WorkflowStartRefusedException> RefusedAtStartAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, Workflow workflow, MachineKernelException refusal)
    {
        var message = $"Workflow '{command.WorkflowId}' was not started: it ends or fails while it starts, because it has "
            + "no blocks to run or a container in it is refused at its entry. Add a block or fix the container.";
        LogRefusedAtStart(logger, refusal, command.WorkflowId, refusal.Code);
        if (command.Kind == WorkflowStartKind.Trigger)
        {
            await AuditAsync(scope, workflow, refusal.Code);
        }

        return new WorkflowStartRefusedException(command.WorkflowId, refusal.Code, message, refusal);
    }

    private async Task WriteRowAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, Guid rootVersionId, string reason, string message,
        Func<Guid, DateTimeOffset, IReadOnlyList<WorkflowExecutionLogEntry>> entriesOf)
    {
        var now = time.GetUtcNow();
        var row = new WorkflowExecutionLog(
            Guid.NewGuid(), command.Fire?.AutomationId, command.WorkflowId, rootVersionId, command.Fire?.TriggerId,
            WorkflowExecutionStatus.Running, now);
        row.EndRefused(reason, now, message);
        try
        {
            await scope.Journal.OpenRunAsync(row, CancellationToken.None);
            await scope.Journal.SaveRunDetailsAsync(
                row.Id, recordLogEntries: true, entriesOf(row.Id, now), [], CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogRowNotWritten(logger, exception, command.WorkflowId);
        }
    }

    private async Task AuditAsync(IWorkflowRunScope scope, Workflow workflow, string code)
    {
        try
        {
            await scope.Audit.WriteAsync(
                new WorkflowAuditEvent(
                    Kind: ReeveWorkflowAuditSink.RefusedAtStart,
                    ActorId: null,
                    SubjectId: workflow.Id,
                    Data: new WorkflowAdmissionAuditData(
                        workflow.Mode,
                        workflow.MaxConcurrentRuns,
                        workflow.MaxQueuedRuns,
                        workflow.OverflowBehavior.ToString(),
                        WorkflowAdmissionOutcomes.Errored,
                        code)),
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogAuditNotWritten(logger, exception, workflow.Id);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} run refused: version {VersionId} of workflow {RefusedWorkflowId} does not compile ({RuleId}).")]
    private static partial void LogDoesNotCompile(ILogger logger, Guid workflowId, Guid versionId, Guid refusedWorkflowId, string ruleId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} run refused: whether version {VersionId} of workflow {JudgedWorkflowId} compiles could not be answered.")]
    private static partial void LogUnanswered(ILogger logger, Exception exception, Guid workflowId, Guid versionId, Guid judgedWorkflowId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} run refused: {Reason}, the first finding is {Code}.")]
    private static partial void LogFindings(ILogger logger, Guid workflowId, string reason, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} run refused while it started ({Code}).")]
    private static partial void LogRefusedAtStart(ILogger logger, Exception exception, Guid workflowId, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId}: the row of a refused start could not be written; the refusal still stands.")]
    private static partial void LogRowNotWritten(ILogger logger, Exception exception, Guid workflowId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to write the audit of a refused start for workflow {WorkflowId}; the refusal still stands.")]
    private static partial void LogAuditNotWritten(ILogger logger, Exception exception, Guid workflowId);
}
