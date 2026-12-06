using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal static class PoolHolderFaults
{
    public static Exception ToPluginException(Exception failure, string resourceId)
    {
        switch (failure)
        {
            case HostCallFailedException { Code: LeaseFaultCodes.HolderUnavailable } unavailable
                when unavailable.Data.TryGetValue(LeaseFaultData.Reason, out var name) && ReasonOf(name) is { } reason:
                return new PluginHolderUnavailableException(resourceId, reason);
            case HostCallFailedException { Code: LeaseFaultCodes.HolderUnconfirmed }:
                return new PluginHolderCallUnconfirmedException(resourceId);
            case HostCallFailedException { Code: LeaseFaultCodes.HolderFailed } failed
                when failed.Data.TryGetValue(LeaseFaultData.ReasonCode, out var reasonCode):
                return new PluginHolderCallFailedException(resourceId, reasonCode);
            case TimeoutException:
                return new PluginHolderCallUnconfirmedException(resourceId);
            default:
                return failure;
        }
    }

    private static PluginHolderUnavailableReason? ReasonOf(string name) =>
        Enum.TryParse<PluginHolderUnavailableReason>(name, out var reason) && Enum.IsDefined(reason) && reason.ToString() == name
            ? reason
            : null;
}
