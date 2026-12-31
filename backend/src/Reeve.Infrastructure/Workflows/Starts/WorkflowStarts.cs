using Microsoft.Extensions.Logging;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed partial class WorkflowStarts(
    IBackendCluster cluster,
    IWorkflowRunScopeFactory scopes,
    WorkflowStartGuards guards,
    WorkflowStartCompiler compiler,
    WorkflowStartAdmitter admitter,
    ILogger<WorkflowStarts> logger) : IWorkflowStarts
{
    public async Task<WorkflowStartResult> StartAsync(WorkflowStartCommand command, CancellationToken cancellationToken) =>
        (await StartWithProgramAsync(command, cancellationToken)).Result;

    public async Task<WorkflowStartedProgram> StartWithProgramAsync(
        WorkflowStartCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var grain = cluster.Grains.GetGrain<IWorkflowGrain>(command.WorkflowId);
        RefuseTooDeep(command);
        var (run, mode) = await AdmitAsync(command, cancellationToken);
        var start = WorkflowRunStart.Of(run.Admission, debugged: command.DebugSessionId is not null, command.Awaited);
        return new WorkflowStartedProgram(await AnswerAsync(grain, command.WorkflowId, start, mode), run.Program);
    }

    private void RefuseTooDeep(WorkflowStartCommand command)
    {
        var depth = command.StartChain.Count;
        if (depth <= WorkflowRunAdmission.MaxWorkflowCallDepth)
        {
            return;
        }

        LogTooDeep(logger, command.WorkflowId, depth, WorkflowRunAdmission.MaxWorkflowCallDepth);
        throw new WorkflowCallDepthExceededException(command.WorkflowId, depth, WorkflowRunAdmission.MaxWorkflowCallDepth);
    }

    private async Task<(WorkflowAdmittedRun Run, WorkflowMode Mode)> AdmitAsync(
        WorkflowStartCommand command, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var tree = await WorkflowStartTree.ReadAsync(scope, command.WorkflowId, cancellationToken);
        await guards.AskHostAsync(command, tree.Root.Version.Id, cancellationToken);
        await guards.RequireScriptingAsync(scope, tree, cancellationToken);
        var compilation = await compiler.CompileAsync(scope, command, tree, cancellationToken);
        var run = await admitter.AdmitAsync(scope, command, compilation, cancellationToken);
        return (run, tree.Root.Workflow.Mode);
    }

    private static async Task<WorkflowStartResult> AnswerAsync(
        IWorkflowGrain grain, Guid workflowId, WorkflowRunStart start, WorkflowMode mode)
    {
        var executionId = start.ExecutionId;
        WorkflowStartAnswer answer;
        try
        {
            answer = await grain.Start(start);
        }
        catch (Exception fault)
        {
            throw WorkflowStartUnansweredException.OutcomeUnknown(workflowId, executionId, fault);
        }

        return answer switch
        {
            WorkflowStartAnswer.Started => new WorkflowStartResult.Started(executionId),
            WorkflowStartAnswer.Queued => new WorkflowStartResult.Queued(executionId),
            WorkflowStartAnswer.RestartPending => new WorkflowStartResult.RestartPending(executionId),
            WorkflowStartAnswer.Refused { Outcome: WorkflowAdmissionOutcomes.Errored } refused =>
                throw new WorkflowConcurrencyException(
                    workflowId, mode.ToString(), refused.Outcome,
                    WorkflowRefusals.Rejected(workflowId, mode.ToString(), refused.Reason)),
            WorkflowStartAnswer.Refused refused => new WorkflowStartResult.NotStarted(refused.Outcome, refused.Reason),
            WorkflowStartAnswer.NotStored => throw WorkflowStartUnansweredException.NotStored(workflowId, executionId),
            _ => throw new InvalidOperationException($"Unknown workflow start answer {answer}."),
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} refused at call depth {CallDepth}, past the limit of {Limit}.")]
    private static partial void LogTooDeep(ILogger logger, Guid workflowId, int callDepth, int limit);
}
