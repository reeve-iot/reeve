using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed class PoolCalls(Func<IPoolReplicas> resolve, PoolLaunches launches)
{
    private readonly Lazy<IPoolReplicas> replicas = new(resolve, LazyThreadSafetyMode.ExecutionAndPublication);

    public PoolLaunches Launches { get; } = launches;

    public PoolFailures Failures { get; } = new(launches);

    public async Task<TResponse> CallAsync<TRequest, TResponse>(
        PoolReplicaId replicaId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken)
    {
        var replica = Published(replicaId)
            ?? throw new PoolCallException(PoolCallCodes.SessionEnded, $"The pool replica {replicaId.Value:N} is not published.");
        return await replica.Caller.CallAsync(target, request, requestInfo, responseInfo, options, cancellationToken).ConfigureAwait(false);
    }

    public bool IsPublished(PoolReplicaId replicaId) => Published(replicaId) is not null;

    public CancellationToken? LostOf(PoolReplicaId replicaId) => Published(replicaId)?.Lost;

    public void Abandon(PoolReplicaId replicaId, string reason) => replicas.Value.Abandon(replicaId, reason);

    private PoolReplica? Published(PoolReplicaId replicaId) =>
        replicas.Value.Find(replicaId) is { } replica && !replica.Lost.IsCancellationRequested ? replica : null;
}
