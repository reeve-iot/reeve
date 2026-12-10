using System.Text.Json.Serialization.Metadata;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class CapturedCreates : IPoolReplicas
{
    private readonly Lock gate = new();
    private readonly List<CreateInstanceRequest> created = [];
    private readonly List<(string PoolId, string Target)> called = [];
    private readonly Dictionary<PoolReplicaId, PoolReplica> wrapped = [];

    public IPoolReplicas Replicas { get; set; } = null!;

    public Func<CreateInstanceRequest, Task>? BeforeCreate { get; set; }

    public IReadOnlyList<CreateInstanceRequest> Created
    {
        get
        {
            lock (gate)
            {
                return [.. created];
            }
        }
    }

    public IReadOnlyList<string> TargetsCalledOn(string poolId)
    {
        lock (gate)
        {
            return [.. called.Where(call => call.PoolId == poolId).Select(call => call.Target)];
        }
    }

    public PoolReplica? TryGetLocal(string poolId) => Wrap(Replicas.TryGetLocal(poolId));

    public PoolReplica? Find(PoolReplicaId replicaId) => Wrap(Replicas.Find(replicaId));

    public void Abandon(PoolReplicaId replicaId, string reason) => Replicas.Abandon(replicaId, reason);

    public async Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) =>
        Wrap(await Replicas.WaitForLocalAsync(poolId, cancellationToken))!;

    private PoolReplica? Wrap(PoolReplica? replica)
    {
        if (replica is null)
        {
            return null;
        }

        lock (gate)
        {
            if (!wrapped.TryGetValue(replica.ReplicaId, out var existing))
            {
                wrapped[replica.ReplicaId] = existing = replica with { Caller = new Recording(replica.Caller, replica.PoolId, this) };
            }

            return existing;
        }
    }

    private Task BeforeAsync(CreateInstanceRequest request) => BeforeCreate?.Invoke(request) ?? Task.CompletedTask;

    private void RecordCall(string poolId, string target)
    {
        lock (gate)
        {
            called.Add((poolId, target));
        }
    }

    private void Record(CreateInstanceRequest request)
    {
        lock (gate)
        {
            created.Add(request);
        }
    }

    private sealed class Recording(IPoolCaller inner, string poolId, CapturedCreates owner) : IPoolCaller
    {
        public async Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            owner.RecordCall(poolId, target);
            if (request is CreateInstanceRequest create)
            {
                await owner.BeforeAsync(create).ConfigureAwait(false);
                owner.Record(create);
            }

            return await inner.CallAsync(target, request, requestInfo, responseInfo, options, cancellationToken).ConfigureAwait(false);
        }
    }
}
