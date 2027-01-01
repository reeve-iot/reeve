using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Waking;

internal sealed record WorkflowRunWaitClaim(
    IReadOnlyList<string> Keys,
    Func<Guid, long, Guid, Task<MachineRunDelivery?>> AttachAsync);

internal interface IWorkflowRunWaitSource
{
    WorkflowRunWaitClaim? Claim(IEnumerable<string> keys);

    void Detach(Guid executionId, string key, long waitSequence);
}
