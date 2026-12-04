using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledCallFailures
{
    public static Exception Map(PoolCallException exception) => exception.Code switch
    {
        PluginCallCodes.PluginNotSupported => new NotSupportedException(exception.Message),
        PoolCallCodes.DeadlineExceeded => new TimeoutException(exception.Message),
        PoolCallCodes.SessionEnded => PoolNotRunning(),
        _ => new PooledPluginCallException(exception.Code, exception.Message, exception.Data),
    };

    public static PooledPluginCallException Malformed(string message) => new(PoolCallCodes.MalformedResponse, message);

    public static PooledPluginCallException PoolNotRunningForResolve(string message) => new(PluginCallCodes.PoolNotRunning, message);

    public static PooledPluginCallException PoolNotRunning() =>
        new(PoolCallCodes.SessionEnded, PooledPlugin.PoolNotRunningMessage);
}
