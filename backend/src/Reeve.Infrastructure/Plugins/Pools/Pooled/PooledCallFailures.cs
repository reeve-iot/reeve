using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledCallFailures
{
    public const string EgressProxyNotConfigured = "egress_proxy_not_configured";
    public const string TypeUnplacedCode = "plugin_type_unplaced";

    public static string TypeUnplacedText(string pluginTypeId) =>
        $"The plugin type '{pluginTypeId}' is not assigned to a pool, so it does not run. Assign it to a pool in Settings > Plugins > Pools ({TypeUnplacedCode}).";

    public static PooledPluginCallException TypeUnplaced(string pluginTypeId) =>
        new(TypeUnplacedCode, TypeUnplacedText(pluginTypeId)) { AwayPoolId = null };

    public static bool MetUnplacedType(Exception exception) =>
        exception is PooledPluginCallException { Code: TypeUnplacedCode };

    public static bool WaitsForPool(Exception exception) =>
        MetNoPool(exception) || MetUnplacedType(exception);

    public static bool CarriesNoVersion(Exception exception) =>
        exception is PooledPluginCallException { Code: PoolCallCodes.SessionEnded or PluginCallCodes.PoolNotRunning }
        || IsDescribeOverrun(exception);

    private static bool IsDescribeOverrun(Exception exception) =>
        exception is PooledPluginCallException { Code: PoolCallCodes.DeadlineExceeded, VerificationProblem: not null };

    public static bool MetNoPool(Exception exception) =>
        exception is PooledPluginCallException { Code: PluginCallCodes.PoolNotRunning };

    public static bool MetNoPoolOrLostIt(Exception exception) =>
        exception is PooledPluginCallException { Code: PoolCallCodes.SessionEnded or PluginCallCodes.PoolNotRunning };

    public static bool MetPoolAbsence(Exception exception) =>
        IsNotPoolHost(exception) || MetNoPoolOrLostIt(exception) || MetForwardTransient(exception);

    private static bool MetForwardTransient(Exception exception) =>
        exception is PooledPluginCallException
        {
            Code: PoolForwardCodes.Gone or PoolForwardCodes.NotHost or PoolForwardCodes.HostFenced or PoolForwardCodes.NotAdmitted
                or PoolForwardCodes.NotTaken or PoolForwardCodes.BuildMismatch
        };

    public static bool MetNoPoolAtOpen(Exception exception) =>
        MetNoPool(exception) && exception is PooledPluginCallException { VerificationProblem: null };

    public static PooledPluginCallException NotPoolHost(PoolHostRefusal refusal) =>
        PooledPluginCallException.OfNotPoolHost(refusal.Message, refusal.NamesOtherHost);

    public static bool IsNotPoolHost(Exception exception) =>
        exception is PooledPluginCallException { Code: PoolHostRefusal.Code };

    public static PooledPluginCallException Malformed(string message) => new(PoolCallCodes.MalformedResponse, message);

    public static PooledPluginCallException PoolNotConnectedForStart(string pluginTypeId, string poolId) =>
        new(
            PluginCallCodes.PoolNotRunning,
            $"The plugin type '{pluginTypeId}' cannot start while the pool '{poolId}' is {PoolFailures.NotConnectedWords} ({PluginCallCodes.PoolNotRunning}).")
        {
            AwayPoolId = poolId, Absence = PoolFailures.NotConnectedWords,
        };

    public static PooledPluginCallException ProxyAddressMissing(string pluginTypeId, string poolId) =>
        new(
            EgressProxyNotConfigured,
            $"The plugin type '{pluginTypeId}' uses network egress and runs in the pool '{poolId}', but no egress proxy address is configured (Plugins:Pools:EgressProxy).");

    public static string RefusedInPool(string problem, string poolId) =>
        $"{problem} Refused by the pool '{poolId}'.";

    public static PooledPluginCallException Verification(string code, string problem, string? unsettledPoolId = null, string? absence = null) =>
        PooledPluginCallException.OfVerification(code, problem, unsettledPoolId: unsettledPoolId, absence: absence);

    public static string NotConnected(string poolId) => $"The pool '{poolId}' that runs this plugin is not connected.";
}
