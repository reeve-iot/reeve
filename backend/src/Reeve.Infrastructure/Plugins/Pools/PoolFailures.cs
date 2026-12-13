using Reeve.Application.ReplicaStatus;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolFailures(PoolLaunches launches)
{
    public const string NotRunningWords = "not running";
    public const string NotConnectedWords = "not connected";

    public Exception Map(PoolCallException exception, string poolId) =>
        exception.Code == PoolCallCodes.SessionEnded ? PoolNotRunning(poolId) : MapOther(exception);

    public Exception Map(PoolCallException exception, string? poolId, string pluginTypeId) =>
        poolId is not null
            ? Map(exception, poolId)
            : exception.Code == PoolCallCodes.SessionEnded ? PooledCallFailures.TypeUnplaced(pluginTypeId) : MapOther(exception);

    private static Exception MapOther(PoolCallException exception) => exception.Code switch
    {
        PluginCallCodes.PluginNotSupported => new NotSupportedException(exception.Message),
        PoolCallCodes.DeadlineExceeded => new TimeoutException(exception.Message),
        _ => new PooledPluginCallException(exception.Code, exception.Message, exception.Data),
    };

    public PooledPluginCallException PoolNotRunning(string? poolId, string pluginTypeId) =>
        poolId is null ? PooledCallFailures.TypeUnplaced(pluginTypeId) : PoolNotRunning(poolId);

    public string PoolNotRunningText(string? poolId, string pluginTypeId) =>
        poolId is null ? PooledCallFailures.TypeUnplacedText(pluginTypeId) : PoolNotRunningText(poolId);

    public PooledPluginCallException PoolNotRunningForOpen(string poolId) =>
        new(PluginCallCodes.PoolNotRunning, PoolNotRunningText(poolId));

    public PooledPluginCallException PoolNotRunningForVerification(string pluginTypeId, string poolId, string reason) =>
        PooledPluginCallException.OfVerification(
            PluginCallCodes.PoolNotRunning,
            $"The plugin type '{pluginTypeId}' cannot be verified while the pool '{poolId}' is {Absent(poolId)}: {reason}.",
            poolId,
            absence: Absent(poolId));

    public string PoolNotRunningHealth(string poolId, PoolPresence presence)
    {
        if (!launches.Connects(poolId))
        {
            return $"The pool '{poolId}' that runs this plugin is not running.";
        }

        return presence.EverPublished
            ? $"{PooledCallFailures.NotConnected(poolId)} Its last session ended at {presence.Since:u}."
            : $"{PooledCallFailures.NotConnected(poolId)} It has not connected since the backend started.";
    }

    public string NoReplicaHostsHealth(string poolId) =>
        $"{PooledCallFailures.NotConnected(poolId)} {char.ToUpperInvariant(ClusterPoolAbsence.NoHostText[0])}{ClusterPoolAbsence.NoHostText[1..]}.";

    public string PoolNotRunningText(string poolId) =>
        launches.Connects(poolId) ? PooledCallFailures.NotConnected(poolId) : PooledPlugin.PoolNotRunningMessage;

    public string PoolEndedReason(string poolId) =>
        launches.Connects(poolId) ? "its session ended" : "the pool process ended";

    public PooledPluginCallException DescribeOverran(string pluginTypeId, string poolId, TimeSpan budget) =>
        PooledCallFailures.Verification(
            PoolCallCodes.DeadlineExceeded,
            $"The plugin type '{pluginTypeId}' could not be verified: the pool '{poolId}' did not describe it within {budget.TotalSeconds:0} s.",
            poolId);

    public PooledPluginCallException PoolEndedDuringVerification(string pluginTypeId, string poolId) =>
        PooledCallFailures.Verification(
            PoolCallCodes.SessionEnded,
            $"The plugin type '{pluginTypeId}' could not be verified: the {PoolNoun(poolId)} '{poolId}' ended while the type was described or, before that, while its build was listed.",
            poolId,
            Absent(poolId));

    public PooledPluginCallException PoolNotRunning(string poolId) =>
        new(PoolCallCodes.SessionEnded, PoolNotRunningText(poolId)) { UnsettledPoolId = poolId, Absence = Absent(poolId) };

    private string PoolNoun(string poolId) => launches.Connects(poolId) ? "pool" : "pool process";

    public string Absent(string poolId) => launches.Connects(poolId) ? NotConnectedWords : NotRunningWords;
}
