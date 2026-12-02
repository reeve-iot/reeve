namespace Reeve.PluginHost.Instances;

internal sealed record DisposalTicket(PoolInstance Instance, LifecycleCall Call);
