using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolForwardFailures
{
    public static PooledPluginCallException Of(string code, PoolForwardDestination destination) => code switch
    {
        PoolForwardCodes.Gone => new(code, $"The plugin instance no longer runs in the pool '{destination.PoolId}' on replica '{destination.Host.ReplicaId}'. Try again once the cluster status shows where it runs."),
        PoolForwardCodes.NotHost => new(code, $"Replica '{destination.Host.ReplicaId}' no longer hosts the pool '{destination.PoolId}'. Try again once the cluster status shows its host."),
        PoolForwardCodes.HostFenced => new(code, $"Replica '{destination.Host.ReplicaId}', which hosts the pool '{destination.PoolId}', is not serving the cluster now. Try again in a moment."),
        PoolForwardCodes.NotAdmitted => new(code, $"Replica '{destination.Host.ReplicaId}' does not admit calls to the plugin instance now: it is still starting, being reloaded, or lacks the permission the call needs."),
        PoolForwardCodes.BuildMismatch => new(code, $"Replica '{destination.Host.ReplicaId}' runs another build than this replica and does not take calls for the pool '{destination.PoolId}' from it. Finish the upgrade so every replica runs one build."),
        PoolForwardCodes.TooLarge => new(code, "The call does not fit in the replica relay, which carries less than a call made on the host of the pool: reduce the size of the request or the response."),
        PoolForwardCodes.Refused => new(code, "The call is of a kind that is not forwarded to the host of the pool."),
        PoolForwardCodes.NotTaken => new(code, $"The call was not delivered and nothing ran. Replica '{destination.Host.ReplicaId}' may be stopping, may run another build without the forward handler, may have its inbound slots full, or the cluster roster could not be read. Try again."),
        _ => new(PoolForwardCodes.Failed, $"The call to replica '{destination.Host.ReplicaId}' failed in the relay or its answer could not be read. It may have run."),
    };

    public static TimeoutException Unconfirmed(PoolForwardDestination destination) =>
        new($"The call to replica '{destination.Host.ReplicaId}' for the pool '{destination.PoolId}' was not confirmed (forward unconfirmed). It may have run.");
}
