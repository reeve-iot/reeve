using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledBinding(Guid instanceId, PoolReplicaId replicaId, IPluginHostServices hostServices)
{
    private const int Started = 0;
    private const int Starting = 1;
    private const int Abandoned = 2;

    private CancellationToken startToken;
    private int state;

    public Guid InstanceId { get; } = instanceId;

    public Guid BindingId { get; } = Guid.NewGuid();

    public PoolReplicaId ReplicaId { get; } = replicaId;

    public IPluginHostServices HostServices { get; } = hostServices;

    public bool StartAbandoned
    {
        get
        {
            var current = Volatile.Read(ref state);
            return current == Abandoned || (current == Starting && startToken.IsCancellationRequested);
        }
    }

    public void BeginStart(CancellationToken cancellationToken)
    {
        startToken = cancellationToken;
        Volatile.Write(ref state, Starting);
    }

    public void EndStart()
    {
        if (startToken.IsCancellationRequested)
        {
            Volatile.Write(ref state, Abandoned);
            throw new OperationCanceledException(startToken);
        }

        Interlocked.CompareExchange(ref state, Started, Starting);
    }
}

internal sealed partial class PooledInstances
{
    [SingleNodeState("The instances this process runs in its own pool replica. A peer replica binds its own instances in its own process, and a restarted process starts with none and binds them again when it starts them.")]
    private readonly ConcurrentDictionary<Guid, PooledBinding> bindings = new();

    private readonly IPooledInstanceCleanup[] cleanups;
    private readonly ILogger<PooledInstances> logger;

    public PooledInstances()
        : this([], NullLogger<PooledInstances>.Instance)
    {
    }

    public PooledInstances(IEnumerable<IPooledInstanceCleanup> cleanups, ILogger<PooledInstances> logger)
    {
        this.cleanups = [.. cleanups];
        this.logger = logger;
    }

    public void Bind(PooledBinding binding)
    {
        while (true)
        {
            if (bindings.TryAdd(binding.InstanceId, binding))
            {
                return;
            }

            if (bindings.TryGetValue(binding.InstanceId, out var replaced) && bindings.TryUpdate(binding.InstanceId, binding, replaced))
            {
                RunCleanups(replaced);
                return;
            }
        }
    }

    public void Unbind(PooledBinding binding)
    {
        if (bindings.TryRemove(KeyValuePair.Create(binding.InstanceId, binding)))
        {
            RunCleanups(binding);
        }
    }

    public IReadOnlyList<Guid> UnbindReplica(PoolReplicaId replicaId)
    {
        var unbound = new List<Guid>();
        foreach (var binding in bindings.Values.Where(binding => binding.ReplicaId == replicaId).ToList())
        {
            if (bindings.TryRemove(KeyValuePair.Create(binding.InstanceId, binding)))
            {
                unbound.Add(binding.InstanceId);
                RunCleanups(binding);
            }
        }

        return unbound;
    }

    public PooledBinding? Find(Guid instanceId, PoolReplicaId replicaId) =>
        bindings.TryGetValue(instanceId, out var binding) && binding.ReplicaId == replicaId && !binding.StartAbandoned ? binding : null;

    public IReadOnlyList<Guid> BoundTo(PoolReplicaId replicaId) =>
        bindings.Values.Where(binding => binding.ReplicaId == replicaId).Select(binding => binding.InstanceId).ToList();

    private void RunCleanups(PooledBinding binding)
    {
        foreach (var cleanup in cleanups)
        {
            try
            {
                cleanup.Unbound(binding);
            }
            catch (Exception exception)
            {
                LogCleanupFailed(logger, exception, binding.InstanceId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A cleanup after the plugin instance {InstanceId} was unbound failed.")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception, Guid instanceId);
}
