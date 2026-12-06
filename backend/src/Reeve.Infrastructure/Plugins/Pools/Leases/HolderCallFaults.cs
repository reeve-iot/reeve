using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Leases;

internal static class HolderCallFaults
{
    public static PoolCallException? ToCallException(Exception exception) =>
        exception switch
        {
            PluginHolderUnavailableException unavailable => new PoolCallException(
                LeaseFaultCodes.HolderUnavailable,
                unavailable.Message,
                new Dictionary<string, string> { [LeaseFaultData.Reason] = unavailable.Reason.ToString() }),
            PluginHolderCallUnconfirmedException unconfirmed => new PoolCallException(LeaseFaultCodes.HolderUnconfirmed, unconfirmed.Message),
            PluginHolderCallFailedException failed => new PoolCallException(
                LeaseFaultCodes.HolderFailed,
                failed.Message,
                new Dictionary<string, string> { [LeaseFaultData.ReasonCode] = failed.ReasonCode }),
            _ => null,
        };
}
