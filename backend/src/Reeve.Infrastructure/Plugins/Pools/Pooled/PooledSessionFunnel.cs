using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledSessionFunnel(PoolCalls calls, Func<PoolReplicaId?> runningOn, Func<string?> poolId, string pluginTypeId) : IPooledFunnel
{
    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        string owner,
        PoolCallClass callClass,
        CancellationToken cancellationToken) =>
        runningOn() is { } replicaId
            ? calls.CallAsync(replicaId, target, request, requestInfo, responseInfo, new PoolCallOptions(deadline, Owner: owner, Class: callClass), cancellationToken)
            : Task.FromException<TResponse>(new PoolCallException(PoolCallCodes.SessionEnded, calls.Failures.PoolNotRunningText(poolId(), pluginTypeId)));
}
