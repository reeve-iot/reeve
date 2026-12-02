using System.Collections.Concurrent;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledBinding(Guid InstanceId, PoolReplicaId ReplicaId, IPluginHostServices HostServices);

internal sealed class PooledInstances
{
    [SingleNodeState("The instances this process runs in its own pool replica. A peer replica binds its own instances in its own process, and a restarted process starts with none and binds them again when it starts them.")]
    private readonly ConcurrentDictionary<Guid, PooledBinding> bindings = new();

    public void Bind(PooledBinding binding) => bindings[binding.InstanceId] = binding;

    public void Unbind(PooledBinding binding) => bindings.TryRemove(KeyValuePair.Create(binding.InstanceId, binding));

    public PooledBinding? Find(Guid instanceId, PoolReplicaId replicaId) =>
        bindings.TryGetValue(instanceId, out var binding) && binding.ReplicaId == replicaId ? binding : null;

    public IReadOnlyList<Guid> BoundTo(PoolReplicaId replicaId) =>
        bindings.Values.Where(binding => binding.ReplicaId == replicaId).Select(binding => binding.InstanceId).ToList();
}
