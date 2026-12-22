#pragma warning disable RWMACHINE001

using Microsoft.Extensions.Logging;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Scripting;
using ReeveWorkflow.Core.Execution;
using WorkflowStartAnswer = Reeve.Infrastructure.Automations.WorkflowStartAnswer;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed class FrontDoorScriptStarter(IWorkflowCalls calls) : IScriptWorkflowStarter
{
    private readonly WorkflowStartRefusalLog refusals = new();

    public async Task<WorkflowStartAnswer> StartAsync(
        ScriptWorkflowStart start, ILogger logger, CancellationToken cancellationToken)
    {
        var command = new WorkflowStartCommand(start.WorkflowId)
        {
            Arguments = start.Inputs ?? new Dictionary<string, object?>(),
            ParentExecutionId = start.ParentExecutionId,
            StartChain = start.StartChain,
        };
        WorkflowCallResult result;
        try
        {
            result = await calls.CallAsync(new WorkflowCall(command), cancellationToken);
        }
        catch (WorkflowStartUnansweredException unanswered) when (unanswered.Kind == WorkflowStartUnansweredKind.RunGone)
        {
            return Refused(logger, WorkflowStartRefusal.NotAdmitted(start.WorkflowId, unanswered.Message));
        }
        catch (WorkflowStartUnansweredException unanswered)
        {
            throw new InvalidOperationException(unanswered.Message, unanswered);
        }
        catch (WorkflowOutcomeLostException lost)
        {
            throw new InvalidOperationException(lost.Message, lost);
        }
        catch (Exception thrown) when (WorkflowStartRefusal.Of(start.WorkflowId, thrown) is not null)
        {
            return Refused(logger, WorkflowStartRefusal.Of(start.WorkflowId, thrown)!);
        }

        if (result is WorkflowCallResult.NotStarted notStarted)
        {
            return Refused(logger, WorkflowStartRefusal.NotAdmitted(start.WorkflowId, $"{notStarted.Outcome} ({notStarted.Reason})"));
        }

        refusals.Admitted(start.WorkflowId);
        return result switch
        {
            WorkflowCallResult.Completed completed => new WorkflowStartAnswer.Returned(completed.Outputs),
            WorkflowCallResult.Parked parked => new WorkflowStartAnswer.Parked(parked.ExecutionId),
            WorkflowCallResult.Failed failed => throw new WorkflowNodeExecutionException(
                failed.Failure.Message, failed.Failure.NodeId ?? "", failed.Failure.BlockTypeId ?? ""),
            WorkflowCallResult.TimedOut timedOut =>
                throw new WorkflowRunTimedOutException(start.WorkflowId, timedOut.TimeoutSeconds),
            WorkflowCallResult.Cancelled cancelled =>
                throw new WorkflowRunCancelledException(start.WorkflowId, cancelled.ExecutionId),
            _ => throw new InvalidOperationException($"Unknown workflow call result {result}."),
        };
    }

    private WorkflowStartAnswer Refused(ILogger logger, WorkflowStartRefusal refusal)
    {
        refusals.Say(logger, refusal, triggerId: null);
        return new WorkflowStartAnswer.Refused(refusal);
    }
}
