using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledCallFailures
{
    public const string EgressProxyNotConfigured = "egress_proxy_not_configured";

    public static bool CarriesNoVersion(Exception exception) =>
        exception is PooledPluginCallException { Code: PoolCallCodes.SessionEnded or PluginCallCodes.PoolNotRunning }
        || IsDescribeOverrun(exception);

    private static bool IsDescribeOverrun(Exception exception) =>
        exception is PooledPluginCallException { Code: PoolCallCodes.DeadlineExceeded, VerificationProblem: not null };

    public static bool MetNoPool(Exception exception) =>
        exception is PooledPluginCallException { Code: PluginCallCodes.PoolNotRunning };

    public static bool MetNoPoolOrLostIt(Exception exception) =>
        exception is PooledPluginCallException { Code: PoolCallCodes.SessionEnded or PluginCallCodes.PoolNotRunning };

    public static bool MetNoPoolAtOpen(Exception exception) =>
        MetNoPool(exception) && exception is PooledPluginCallException { VerificationProblem: null };

    public static Exception Map(PoolCallException exception, string poolId) => exception.Code switch
    {
        PluginCallCodes.PluginNotSupported => new NotSupportedException(exception.Message),
        PoolCallCodes.DeadlineExceeded => new TimeoutException(exception.Message),
        PoolCallCodes.SessionEnded => PoolNotRunning(poolId),
        _ => new PooledPluginCallException(exception.Code, exception.Message, exception.Data),
    };

    public static PooledPluginCallException Malformed(string message) => new(PoolCallCodes.MalformedResponse, message);

    public static PooledPluginCallException PoolNotConnectedForStart(string pluginTypeId, string poolId) =>
        new(
            PluginCallCodes.PoolNotRunning,
            $"The plugin type '{pluginTypeId}' cannot start while the pool '{poolId}' is not connected ({PluginCallCodes.PoolNotRunning}).")
        {
            AwayPoolId = poolId,
        };

    public static PooledPluginCallException PoolNotRunningForStart(string pluginTypeId, string poolId, TimeSpan waited) =>
        new(
            PluginCallCodes.PoolNotRunning,
            $"The plugin type '{pluginTypeId}' cannot start while the pool '{poolId}' is not running ({PluginCallCodes.PoolNotRunning}): the pool did not come up within {waited.TotalSeconds:0} s.");

    public static PooledPluginCallException ProxyAddressMissing(string pluginTypeId, string poolId) =>
        new(
            EgressProxyNotConfigured,
            $"The plugin type '{pluginTypeId}' uses network egress and runs in the pool '{poolId}', which connects from outside, but no egress proxy address is configured for such pools (Plugins:Pools:EgressProxy).");

    public static PooledPluginCallException PoolNotRunningForOpen(string poolId) =>
        new(PluginCallCodes.PoolNotRunning, PoolNotRunningText(poolId));

    public static PooledPluginCallException PoolNotRunningForVerification(string pluginTypeId, string poolId, string reason) =>
        PooledPluginCallException.OfVerification(
            PluginCallCodes.PoolNotRunning,
            $"The plugin type '{pluginTypeId}' cannot be verified while the pool '{poolId}' is {Absent(poolId)}: {reason}.",
            PoolIds.ConnectsFromOutside(poolId) ? poolId : null);

    public static string PoolNotRunningHealth(string poolId, PoolPresence presence)
    {
        if (!PoolIds.ConnectsFromOutside(poolId))
        {
            return $"The pool '{poolId}' that runs this plugin is not running.";
        }

        return presence.EverPublished
            ? $"{NotConnected(poolId)} Its last session ended at {presence.Since:u}."
            : $"{NotConnected(poolId)} It has not connected since the backend started.";
    }

    public static string PoolNotRunningText(string poolId) =>
        PoolIds.ConnectsFromOutside(poolId) ? NotConnected(poolId) : PooledPlugin.PoolNotRunningMessage;

    public static string PoolEndedReason(string poolId) =>
        PoolIds.ConnectsFromOutside(poolId) ? "its session ended" : "the pool process ended";

    public static string RefusedInPool(string problem, string poolId) =>
        $"{problem} Refused by the pool '{poolId}'.";

    public static PooledPluginCallException DescribeOverran(string pluginTypeId, string poolId, TimeSpan budget) =>
        Verification(
            PoolCallCodes.DeadlineExceeded,
            $"The plugin type '{pluginTypeId}' could not be verified: the pool '{poolId}' did not describe it within {budget.TotalSeconds:0} s.",
            UnsettledOf(poolId));

    public static PooledPluginCallException PoolEndedDuringVerification(string pluginTypeId, string poolId) =>
        Verification(
            PoolCallCodes.SessionEnded,
            $"The plugin type '{pluginTypeId}' could not be verified: the {PoolNoun(poolId)} '{poolId}' ended while the type was described or, before that, while its build was listed.",
            UnsettledOf(poolId));

    public static PooledPluginCallException Verification(string code, string problem, string? unsettledPoolId = null) =>
        PooledPluginCallException.OfVerification(code, problem, unsettledPoolId: unsettledPoolId);

    public static PooledPluginCallException PoolNotRunning(string poolId) =>
        new(PoolCallCodes.SessionEnded, PoolNotRunningText(poolId)) { UnsettledPoolId = UnsettledOf(poolId) };

    private static string? UnsettledOf(string poolId) => PoolIds.ConnectsFromOutside(poolId) ? poolId : null;

    private static string NotConnected(string poolId) => $"The pool '{poolId}' that runs this plugin is not connected.";

    private static string PoolNoun(string poolId) => PoolIds.ConnectsFromOutside(poolId) ? "pool" : "pool process";

    private static string Absent(string poolId) => PoolIds.ConnectsFromOutside(poolId) ? "not connected" : "not running";
}
