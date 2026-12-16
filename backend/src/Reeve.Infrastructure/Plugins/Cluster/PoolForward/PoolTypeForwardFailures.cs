using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolTypeForwardFailures
{
    public static PooledPluginCallException Of(string code, PoolTypeForwardDestination destination) => code switch
    {
        PoolForwardCodes.NotHost or PoolForwardCodes.Gone => new(PoolForwardCodes.NotHost, $"The replica that took the call no longer hosts the pool '{destination.PoolId}'. Nothing ran. Try again in a moment."),
        PoolForwardCodes.HostFenced => new(code, $"The replica that hosts the pool '{destination.PoolId}' is not serving the cluster now. Nothing ran. Try again in a moment."),
        PoolForwardCodes.BuildMismatch => new(code, $"The replica that hosts the pool '{destination.PoolId}' runs another build than this replica and does not take calls for the pool from it. Nothing ran. Finish the upgrade so every replica runs one build."),
        PoolForwardCodes.TooLarge => new(PoolTypeForwardCodes.ResponseTooLarge, "The answer of the host of the pool does not fit in the replica relay, which carries less than a call made on the host of the pool: reduce the size of the response."),
        PoolForwardCodes.Refused => new(code, "The call is of a kind that the host of the pool does not take from other replicas. Nothing ran."),
        PoolForwardCodes.NotTaken => new(code, $"The call was not delivered and nothing ran. The replica that hosts the pool '{destination.PoolId}' may be stopping, may run another build without the forward handler, or may have its inbound slots full. Try again."),
        _ => new(PoolForwardCodes.Failed, $"The call to the host of the pool '{destination.PoolId}' failed in the relay or its answer could not be read. It may have run."),
    };

    public static PooledPluginCallException NotRun(OwnerNotRunReason reason, PoolTypeForwardDestination destination) => reason switch
    {
        OwnerNotRunReason.NoOwner => PooledPluginCallException.OfNotPoolHost(
            $"No replica hosts the pool '{destination.PoolId}' now. Nothing ran. Try again once the pool is connected to a replica.", namesOtherHost: false),
        OwnerNotRunReason.TooLarge => new(PoolTypeForwardCodes.RequestTooLarge, $"The request to the host of the pool '{destination.PoolId}' does not fit in the replica relay, which carries less than a call made on the host of the pool: reduce the size of the request. Nothing ran."),
        _ => Of(PoolForwardCodes.NotTaken, destination),
    };

    public static TimeoutException Unconfirmed(PoolTypeForwardDestination destination) =>
        new($"The call to the host of the pool '{destination.PoolId}' was not confirmed (forward unconfirmed). It may have run.");
}
