namespace Reeve.Application.Abstractions;

public abstract record FlowStartPlacement
{
    private FlowStartPlacement()
    {
    }

    public sealed record Here : FlowStartPlacement;

    public sealed record Host(ReplicaProcess Process) : FlowStartPlacement;

    public sealed record NoHost : FlowStartPlacement;
}

public interface IFlowStartPlacement
{
    Task<FlowStartPlacement> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken);

    Task<FlowStartPlacement> ForInstanceTypeAsync(Guid instanceId, CancellationToken cancellationToken);

    Task<FlowStartPlacement> ForRunningInstanceAsync(Guid instanceId, CancellationToken cancellationToken);

    Task<FlowStartPlacement> ForRepairAsync(Guid alertId, CancellationToken cancellationToken);
}
