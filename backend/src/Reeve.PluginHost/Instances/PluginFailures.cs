using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal static class PluginFailures
{
    public static PoolCallException ToCallException(Exception exception) =>
        exception switch
        {
            PoolCallException call => call,
            NotSupportedException => new PoolCallException(PluginCallCodes.PluginNotSupported, exception.Message),
            PluginHolderUnavailableException => new PoolCallException(PluginCallCodes.PluginForwardedAgain, exception.Message),
            ArgumentException => new PoolCallException(PluginCallCodes.PluginArgumentInvalid, $"{exception.GetType().Name}: {exception.Message}"),
            _ => new PoolCallException(PluginCallCodes.PluginFailed, $"{exception.GetType().Name}: {exception.Message}"),
        };
}
