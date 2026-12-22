#pragma warning disable RWMACHINE001

using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed partial class WorkflowStartGuards(
    IWorkflowStartAdmission admission,
    IWorkflowNodeValidator nodeValidator,
    IWorkflowBlocks blocks,
    ILogger<WorkflowStartGuards> logger)
{
    private const string StartUnanswered = "Whether this workflow may start could not be answered.";

    public Task AskHostAsync(WorkflowStartCommand command, Guid versionId, CancellationToken cancellationToken) =>
        AskHostAsync(command.RequestFor(versionId), cancellationToken);

    public async Task AskHostAsync(WorkflowStartRequest request, CancellationToken cancellationToken)
    {
        var decision = await AskAsync(
            request.WorkflowId, "start admission", ct => admission.DecideAsync(request, ct), cancellationToken);
        if (decision.IsAdmitted)
        {
            return;
        }

        LogRefusedByHost(logger, request.WorkflowId, request.Kind, decision.Code!);
        throw new WorkflowStartRefusedException(request.WorkflowId, decision.Code!, decision.Message!);
    }

    public async Task RequireScriptingAsync(
        IWorkflowRunScope scope, WorkflowStartTree tree, CancellationToken cancellationToken)
    {
        foreach (var (workflow, version) in tree.Callees.Prepend(tree.Root))
        {
            if (!await WorkflowScriptingGate.PermitsAsync(
                    blocks, scope.Authorization, scope.Audit, logger, workflow, version,
                    WorkflowScriptingGate.AtAdmission, workflow.Id, cancellationToken))
            {
                throw new WorkflowScriptingPermissionException();
            }
        }
    }

    public Task<IReadOnlyList<WorkflowValidationFinding>> ValidateNodesAsync(
        Guid workflowId, WorkflowVersion version, WorkflowProgram program, CancellationToken cancellationToken)
    {
        var request = WorkflowNodeValidationRequest.For(version, program, WorkflowValidationPhase.Admission);
        return AskAsync(
            workflowId, "node validator", ct => nodeValidator.ValidateAsync(request, ct), cancellationToken);
    }

    private async Task<TAnswer> AskAsync<TAnswer>(
        Guid workflowId, string asked, Func<CancellationToken, ValueTask<TAnswer>> ask, CancellationToken cancellationToken)
        where TAnswer : class
    {
        TAnswer? answer;
        try
        {
            answer = await ask(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception fault)
        {
            LogHostThrew(logger, fault, workflowId, asked);
            throw Unanswered(workflowId, fault);
        }

        if (answer is null)
        {
            LogHostAnsweredNothing(logger, workflowId, asked);
            throw Unanswered(workflowId, null);
        }

        return answer;
    }

    private static WorkflowStartRefusedException Unanswered(Guid workflowId, Exception? fault) =>
        new(workflowId, WorkflowStartRefusalCodes.AdmissionFaulted, StartUnanswered, fault);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workflow {WorkflowId} start ({Kind}) refused by the host: {Code}.")]
    private static partial void LogRefusedByHost(ILogger logger, Guid workflowId, WorkflowStartKind kind, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} start refused: the host's {Asked} threw.")]
    private static partial void LogHostThrew(ILogger logger, Exception exception, Guid workflowId, string asked);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId} start refused: the host's {Asked} answered nothing.")]
    private static partial void LogHostAnsweredNothing(ILogger logger, Guid workflowId, string asked);
}
