namespace Reeve.Application.Abstractions;

public abstract record FlowStartPlacement
{
    private FlowStartPlacement()
    {
    }

    public sealed record Here : FlowStartPlacement;

    public sealed record PoolHost(string PoolId) : FlowStartPlacement;

    public sealed record SupervisedInstance(Guid InstanceId) : FlowStartPlacement;
}

public interface IFlowStartPlacement
{
    Task<FlowStartPlacement> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken);

    Task<FlowStartPlacement> ForInstanceTypeAsync(Guid instanceId, CancellationToken cancellationToken);

    Task<FlowStartPlacement> ForRunningInstanceAsync(Guid instanceId, CancellationToken cancellationToken);

    Task<FlowStartPlacement> ForRepairAsync(Guid alertId, CancellationToken cancellationToken);
}
