using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal static class PluginFailures
{
    public static PoolCallException ToCallException(Exception exception) =>
        exception is NotSupportedException
            ? new PoolCallException(PluginCallCodes.PluginNotSupported, exception.Message)
            : new PoolCallException(PluginCallCodes.PluginFailed, $"{exception.GetType().Name}: {exception.Message}");
}
