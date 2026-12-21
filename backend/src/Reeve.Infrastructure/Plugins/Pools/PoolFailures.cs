using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolFailures
{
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
        new(PluginCallCodes.PoolNotRunning, PoolNotRunningText(poolId)) { UnsettledPoolId = poolId, Absence = Absent(poolId) };

    public PooledPluginCallException PoolNotRunningForVerification(string pluginTypeId, string poolId, string reason) =>
        PooledPluginCallException.OfVerification(
            PluginCallCodes.PoolNotRunning,
            $"The plugin type '{pluginTypeId}' cannot be verified while the pool '{poolId}' is {Absent(poolId)}: {reason}.",
            poolId,
            absence: Absent(poolId));

    public string PoolNotRunningHealth(string poolId) => PooledCallFailures.NotConnected(poolId);

    public string PoolNotRunningText(string poolId) => PooledCallFailures.NotConnected(poolId);

    public PooledPluginCallException DescribeOverran(string pluginTypeId, string poolId, TimeSpan budget) =>
        PooledCallFailures.Verification(
            PoolCallCodes.DeadlineExceeded,
            $"The plugin type '{pluginTypeId}' could not be verified: the pool '{poolId}' did not describe it within {budget.TotalSeconds:0} s.",
            poolId);

    public PooledPluginCallException PoolNotRegisteredForVerification(string pluginTypeId, string poolId) =>
        PooledCallFailures.Verification(
            PoolCallCodes.SessionEnded,
            $"The plugin type '{pluginTypeId}' could not be verified: this backend replica is not registered with the pool '{poolId}' yet, so the pool cannot fetch the build from it. Try again in a few seconds.",
            poolId,
            Absent(poolId));

    public PooledPluginCallException DescribeBetweenBuilds(string pluginTypeId, string poolId, string code, string problem) =>
        new(code, $"The plugin type '{pluginTypeId}' could not be verified: the pool '{poolId}' runs a build other than this replica's and its description failed ({code}): {problem} This is not kept as a verdict; the next ensure repeats it.");

    public PooledPluginCallException PoolEndedDuringVerification(string pluginTypeId, string poolId) =>
        PooledCallFailures.Verification(
            PoolCallCodes.SessionEnded,
            $"The plugin type '{pluginTypeId}' could not be verified: the pool '{poolId}' ended while the type was described or, before that, while its build was listed.",
            poolId,
            Absent(poolId));

    public PooledPluginCallException PoolNotRunning(string poolId) =>
        new(PoolCallCodes.SessionEnded, PoolNotRunningText(poolId)) { UnsettledPoolId = poolId, Absence = Absent(poolId) };

    public string Absent(string poolId) => NotConnectedWords;
}
