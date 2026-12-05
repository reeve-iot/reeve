using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledCallFailures
{
    private const string VerificationKey = "verification";

    public static Exception Map(PoolCallException exception) => exception.Code switch
    {
        PluginCallCodes.PluginNotSupported => new NotSupportedException(exception.Message),
        PoolCallCodes.DeadlineExceeded => new TimeoutException(exception.Message),
        PoolCallCodes.SessionEnded => PoolNotRunning(),
        _ => new PooledPluginCallException(exception.Code, exception.Message, exception.Data),
    };

    public static PooledPluginCallException Malformed(string message) => new(PoolCallCodes.MalformedResponse, message);

    public static PooledPluginCallException PoolNotRunningForStart(string pluginTypeId, TimeSpan waited) =>
        new(
            PluginCallCodes.PoolNotRunning,
            $"The plugin type '{pluginTypeId}' cannot start while the default pool is not running ({PluginCallCodes.PoolNotRunning}): the pool did not come up within {waited.TotalSeconds:0} s.");

    public static PooledPluginCallException PoolNotRunningForVerification(string pluginTypeId, string reason) =>
        Verification(
            PluginCallCodes.PoolNotRunning,
            $"The plugin type '{pluginTypeId}' cannot be verified while the default pool is not running ({PluginCallCodes.PoolNotRunning}): {reason}.");

    public static PooledPluginCallException Verification(string code, string message) =>
        new(code, message, new Dictionary<string, string> { [VerificationKey] = string.Empty });

    public static bool IsVerification(PooledPluginCallException exception) => exception.Data.ContainsKey(VerificationKey);

    public static PooledPluginCallException PoolNotRunning() =>
        new(PoolCallCodes.SessionEnded, PooledPlugin.PoolNotRunningMessage);
}
