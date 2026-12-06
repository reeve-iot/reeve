namespace Reeve.PluginHost.Instances;

internal sealed record DisposalTicket(PoolInstance Instance, LifecycleCall? Call, IReadOnlyList<LifecycleCall> InFlight)
{
    public bool IsDeferred => Call is null;
}
