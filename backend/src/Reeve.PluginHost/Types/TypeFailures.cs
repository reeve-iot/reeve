using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Types;

internal static class TypeFailures
{
    public static PoolCallException? FaultOf(Exception exception)
    {
        if (exception is PoolCallException)
        {
            return null;
        }

        var call = PluginFailures.ToCallException(exception);
        return new PoolCallException(call.Code, PoolCallLimits.CutMessage(call.Message));
    }
}
