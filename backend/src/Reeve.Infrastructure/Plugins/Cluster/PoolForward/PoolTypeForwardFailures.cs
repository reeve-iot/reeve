using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolTypeForwardFailures
{
    public static PooledPluginCallException Of(string code, PoolTypeForwardDestination destination) => code switch
    {
        PoolForwardCodes.NotHost or PoolForwardCodes.Gone => new(PoolForwardCodes.NotHost, $"Replica '{destination.Host.ReplicaId}' no longer hosts the pool '{destination.PoolId}'. Nothing ran. Try again once the cluster status shows its host."),
        PoolForwardCodes.HostFenced => new(code, $"Replica '{destination.Host.ReplicaId}', which hosts the pool '{destination.PoolId}', is not serving the cluster now. Nothing ran. Try again in a moment."),
        PoolForwardCodes.BuildMismatch => new(code, $"Replica '{destination.Host.ReplicaId}' runs another build than this replica and does not take calls for the pool '{destination.PoolId}' from it. Nothing ran. Finish the upgrade so every replica runs one build."),
        PoolForwardCodes.TooLarge => new(PoolTypeForwardCodes.ResponseTooLarge, "The answer of the host of the pool does not fit in the replica relay, which carries less than a call made on the host of the pool: reduce the size of the response."),
        PoolForwardCodes.Refused => new(code, "The call is of a kind that the host of the pool does not take from other replicas. Nothing ran."),
        PoolForwardCodes.NotTaken => new(code, $"The call was not delivered and nothing ran. Replica '{destination.Host.ReplicaId}' may be stopping, may run another build without the forward handler, may have its inbound slots full, or the cluster roster could not be read. Try again."),
        _ => new(PoolForwardCodes.Failed, $"The call to replica '{destination.Host.ReplicaId}' failed in the relay or its answer could not be read. It may have run."),
    };

    public static PooledPluginCallException RequestTooLarge(PoolTypeForwardDestination destination) =>
        new(PoolTypeForwardCodes.RequestTooLarge, $"The request to the host of the pool '{destination.PoolId}' does not fit in the replica relay, which carries less than a call made on the host of the pool: reduce the size of the request. Nothing ran.");

    public static TimeoutException Unconfirmed(PoolTypeForwardDestination destination) =>
        new($"The call to replica '{destination.Host.ReplicaId}' for the pool '{destination.PoolId}' was not confirmed (forward unconfirmed). It may have run.");
}
