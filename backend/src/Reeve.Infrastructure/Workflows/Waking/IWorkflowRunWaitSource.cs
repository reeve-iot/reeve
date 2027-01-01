using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Waking;

internal interface IWorkflowRunWaitSource
{
    IReadOnlyList<string> Claim(IEnumerable<string> keys);

    Task<MachineRunDelivery?> AttachAsync(Guid executionId, IReadOnlyList<string> keys, long waitSequence, Guid ownerId);

    void Detach(Guid executionId, string key, long waitSequence);
}
