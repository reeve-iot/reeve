using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolForwardFailures
{
    public static PooledPluginCallException Of(string code, PoolForwardDestination destination) => code switch
    {
        PoolForwardCodes.Gone => new(code, $"The plugin instance no longer runs in the pool '{destination.PoolId}' as this replica saw it. Try again once the cluster status shows where it runs."),
        PoolForwardCodes.NotHost => new(code, $"The replica that took the call no longer hosts the pool '{destination.PoolId}' or the session this replica saw. Try again once the cluster status shows its host."),
        PoolForwardCodes.HostFenced => new(code, $"The replica that hosts the pool '{destination.PoolId}' is not serving the cluster now. Try again in a moment."),
        PoolForwardCodes.NotAdmitted => new(code, $"The replica that hosts the pool '{destination.PoolId}' does not admit calls to the plugin instance now: it is still starting, being reloaded, or lacks the permission the call needs."),
        PoolForwardCodes.BuildMismatch => new(code, $"The replica that hosts the pool '{destination.PoolId}' runs another build than this replica and does not take calls for the pool from it. Finish the upgrade so every replica runs one build."),
        PoolForwardCodes.TooLarge => new(code, "The call does not fit in the replica relay, which carries less than a call made on the host of the pool: reduce the size of the request or the response."),
        PoolForwardCodes.Refused => new(code, "The call is of a kind that is not forwarded to the host of the pool."),
        PoolForwardCodes.NotTaken => new(code, $"The call was not delivered and nothing ran. The replica that hosts the pool '{destination.PoolId}' may be stopping, may run another build without the forward handler, or may have its inbound slots full. Try again."),
        _ => new(PoolForwardCodes.Failed, $"The call to the host of the pool '{destination.PoolId}' failed in the relay or its answer could not be read. It may have run."),
    };

    public static PooledPluginCallException NotRun(OwnerNotRunReason reason, PoolForwardDestination destination) => reason switch
    {
        OwnerNotRunReason.NoOwner => PooledPluginCallException.OfNotPoolHost(
            $"No replica hosts the pool '{destination.PoolId}' now. Nothing ran. Try again once the pool is connected to a replica.", namesOtherHost: false),
        OwnerNotRunReason.TooLarge => Of(PoolForwardCodes.TooLarge, destination),
        _ => Of(PoolForwardCodes.NotTaken, destination),
    };

    public static TimeoutException Unconfirmed(PoolForwardDestination destination) =>
        new($"The call to the host of the pool '{destination.PoolId}' was not confirmed (forward unconfirmed). It may have run.");
}
