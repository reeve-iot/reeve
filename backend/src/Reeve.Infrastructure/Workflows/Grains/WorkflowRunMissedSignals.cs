#pragma warning disable RWMACHINE001
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunMissedSignals
{
    private readonly List<MachineRunDelivery> deliveries = [];
    private bool cancel;

    public bool Any => cancel || deliveries.Count > 0;

    public void Cancel() => cancel = true;

    public void Delivery(MachineRunDelivery delivery) => deliveries.Add(delivery);

    public void Clear()
    {
        deliveries.Clear();
        cancel = false;
    }

    public (IReadOnlyList<MachineRunDelivery> Undelivered, bool CancelPending) Merge(
        IReadOnlyList<MachineRunDelivery> undelivered, bool cancelPending) =>
        ([.. undelivered, .. deliveries], cancelPending || cancel);
}
