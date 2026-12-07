using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledCallFailures
{
    public static bool CarriesNoVersion(Exception exception) =>
        exception is PooledPluginCallException { Code: PoolCallCodes.SessionEnded or PluginCallCodes.PoolNotRunning }
        || IsDescribeOverrun(exception);

    private static bool IsDescribeOverrun(Exception exception) =>
        exception is PooledPluginCallException { Code: PoolCallCodes.DeadlineExceeded, VerificationProblem: not null };

    public static bool MetNoPool(Exception exception) =>
        exception is PooledPluginCallException { Code: PluginCallCodes.PoolNotRunning };

    public static Exception Map(PoolCallException exception) => exception.Code switch
    {
        PluginCallCodes.PluginNotSupported => new NotSupportedException(exception.Message),
        PoolCallCodes.DeadlineExceeded => new TimeoutException(exception.Message),
        PoolCallCodes.SessionEnded => PoolNotRunning(),
        _ => new PooledPluginCallException(exception.Code, exception.Message, exception.Data),
    };

    public static PooledPluginCallException Malformed(string message) => new(PoolCallCodes.MalformedResponse, message);

    public static PooledPluginCallException PoolNotRunningForStart(string pluginTypeId, string poolId, TimeSpan waited) =>
        new(
            PluginCallCodes.PoolNotRunning,
            $"The plugin type '{pluginTypeId}' cannot start while the pool '{poolId}' is not running ({PluginCallCodes.PoolNotRunning}): the pool did not come up within {waited.TotalSeconds:0} s.");

    public static PooledPluginCallException PoolNotRunningForVerification(string pluginTypeId, string poolId, string reason) =>
        Verification(
            PluginCallCodes.PoolNotRunning,
            $"The plugin type '{pluginTypeId}' cannot be verified while the pool '{poolId}' is not running: {reason}.");

    public static string PoolNotRunningHealth(string poolId) =>
        $"The pool '{poolId}' that runs this plugin is not running.";

    public static string RefusedInPool(string problem, string poolId) =>
        $"{problem} Refused by the pool '{poolId}'.";

    public static PooledPluginCallException DescribeOverran(string pluginTypeId, TimeSpan budget) =>
        Verification(
            PoolCallCodes.DeadlineExceeded,
            $"The plugin type '{pluginTypeId}' could not be verified: the pool did not describe it within {budget.TotalSeconds:0} s.");

    public static PooledPluginCallException PoolEndedDuringVerification(string pluginTypeId) =>
        Verification(
            PoolCallCodes.SessionEnded,
            $"The plugin type '{pluginTypeId}' could not be verified: the pool process ended while the type was described.");

    public static PooledPluginCallException Verification(string code, string problem) =>
        PooledPluginCallException.OfVerification(code, problem);

    public static PooledPluginCallException PoolNotRunning() =>
        new(PoolCallCodes.SessionEnded, PooledPlugin.PoolNotRunningMessage);
}
