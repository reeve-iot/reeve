#pragma warning disable RWMACHINE001

using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed class WorkflowLinkGate(
    WorkflowStartGuards guards, WorkflowStartCommand command, Guid executionId) : ILinkGate
{
    public WorkflowStartRefusedException? Refusal { get; private set; }

    public async ValueTask<MachineLinkVerdict> DecideAsync(
        MachineLinkGateRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await guards.AskHostAsync(
                new WorkflowStartRequest(request.CalleeWorkflowId, request.CalleeVersionId, WorkflowStartKind.SubWorkflow)
                {
                    ParentExecutionId = executionId,
                    CallDepth = command.StartChain.Count + 1,
                },
                cancellationToken);
            return MachineLinkVerdict.Allowed;
        }
        catch (WorkflowStartRefusedException refusal)
        {
            Refusal = refusal;
            return MachineLinkVerdict.Refused(refusal.Message);
        }
    }
}
