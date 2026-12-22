#pragma warning disable RWMACHINE001
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed record WorkflowRunHandBackPlan(WorkflowRunHandBack? HandBack, IReadOnlyList<MachineRunDelivery> Dropped)
{
    public static WorkflowRunHandBackPlan For(
        IReadOnlyList<MachineRunDelivery> undelivered,
        bool cancelPending,
        bool afterLost,
        IReadOnlySet<MachineRunDelivery> receivedAfterLost)
    {
        var dropped = afterLost ? undelivered.Where(receivedAfterLost.Contains).ToList() : [];
        var carried = undelivered
            .Where(delivery => !afterLost || !receivedAfterLost.Contains(delivery))
            .Select(WorkflowRunDeliveries.ToGrain)
            .ToArray();
        var handBack = carried.Length > 0 || cancelPending ? new WorkflowRunHandBack(carried, cancelPending, afterLost) : null;
        return new WorkflowRunHandBackPlan(handBack, dropped);
    }
}
