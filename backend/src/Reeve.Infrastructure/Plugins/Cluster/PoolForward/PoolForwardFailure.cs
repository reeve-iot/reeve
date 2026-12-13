using System.Text.Json;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolForwardFailure
{
    public static PoolCallException Of(Exception exception) => exception switch
    {
        PoolCallException failure => failure,
        PooledPluginCallException failure => new PoolCallException(failure.Code, failure.Message, failure.Data),
        TimeoutException failure => new PoolCallException(PoolCallCodes.DeadlineExceeded, failure.Message),
        NotSupportedException failure => new PoolCallException(PluginCallCodes.PluginNotSupported, failure.Message),
        JsonException => new PoolCallException(PoolCallCodes.MalformedRequest, "The forwarded body does not fit the target."),
        _ => new PoolCallException(PoolForwardCodes.Failed, "The host of the pool could not complete the call and gave no further reason. It may have run."),
    };
}
