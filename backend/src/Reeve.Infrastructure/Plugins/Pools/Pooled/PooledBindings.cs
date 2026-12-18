using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal enum PooledBindingKind
{
    Instance,
    Type,
    Viewer,
}

[Flags]
internal enum BindingKinds
{
    Instance = 1,
    Type = 2,
    Viewer = 4,
    Any = Instance | Type,
}

internal sealed record PooledRunContext(Guid OwnerUserId, Guid ExecutionId, ImmutableStack<Guid> TriggerChain);

internal sealed class PooledBinding(PooledBindingKind kind, string pluginTypeId, Guid subjectId, PoolReplicaId replicaId, IPluginHostServices hostServices, PooledRunContext? run = null)
{
    private const int Started = 0;
    private const int Starting = 1;
    private const int Abandoned = 2;

    private readonly CancellationTokenSource ended = new();

    private CancellationToken startToken;
    private int state;

    public PooledBindingKind Kind { get; } = kind;

    public string PluginTypeId { get; } = pluginTypeId;

    public Guid SubjectId { get; } = subjectId;

    public Guid BindingId { get; } = Guid.NewGuid();

    public PoolReplicaId ReplicaId { get; } = replicaId;

    public IPluginHostServices HostServices { get; } = hostServices;

    public PooledRunContext? Run { get; } = run;

    public CancellationToken Ended => ended.Token;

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

    public void End() => ended.Cancel();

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

internal sealed partial class PooledBindings
{
    private readonly Lock gate = new();

    [SingleNodeState("The bindings this process holds in its own pool replica. A peer replica binds its own in its own process, and a restarted process starts with none and binds them again when it starts them.")]
    private readonly ConcurrentDictionary<Guid, PooledBinding> bindings = new();

    [SingleNodeState("The Instance binding of each plugin instance this process runs in its own pool replica, beside the bindings table.")]
    private readonly ConcurrentDictionary<Guid, PooledBinding> instanceBindings = new();

    private readonly IPooledBindingCleanup[] cleanups;
    private readonly ILogger<PooledBindings> logger;

    public PooledBindings()
        : this([], NullLogger<PooledBindings>.Instance)
    {
    }

    public PooledBindings(IEnumerable<IPooledBindingCleanup> cleanups, ILogger<PooledBindings> logger)
    {
        this.cleanups = [.. cleanups];
        this.logger = logger;
    }

    public void Bind(PooledBinding binding)
    {
        PooledBinding? replaced = null;
        lock (gate)
        {
            bindings[binding.BindingId] = binding;
            if (binding.Kind == PooledBindingKind.Instance)
            {
                if (instanceBindings.TryGetValue(binding.SubjectId, out replaced))
                {
                    bindings.TryRemove(replaced.BindingId, out _);
                }

                instanceBindings[binding.SubjectId] = binding;
            }
        }

        if (replaced is not null)
        {
            End(replaced);
        }
    }

    public void Unbind(PooledBinding binding)
    {
        bool removed;
        lock (gate)
        {
            removed = bindings.TryRemove(KeyValuePair.Create(binding.BindingId, binding));
            if (removed && binding.Kind == PooledBindingKind.Instance)
            {
                instanceBindings.TryRemove(KeyValuePair.Create(binding.SubjectId, binding));
            }
        }

        if (removed)
        {
            End(binding);
        }
    }

    public IReadOnlyList<Guid> UnbindReplica(PoolReplicaId replicaId)
    {
        List<PooledBinding> removed = [];
        lock (gate)
        {
            foreach (var binding in bindings.Values.Where(binding => binding.ReplicaId == replicaId))
            {
                bindings.TryRemove(binding.BindingId, out _);
                if (binding.Kind == PooledBindingKind.Instance)
                {
                    instanceBindings.TryRemove(KeyValuePair.Create(binding.SubjectId, binding));
                }

                removed.Add(binding);
            }
        }

        foreach (var binding in removed)
        {
            End(binding);
        }

        return [.. removed.Where(binding => binding.Kind == PooledBindingKind.Instance).Select(binding => binding.SubjectId)];
    }

    public void UnbindViewers(PoolReplicaId replicaId)
    {
        foreach (var binding in bindings.Values.Where(binding => binding.Kind == PooledBindingKind.Viewer && binding.ReplicaId == replicaId).ToList())
        {
            Unbind(binding);
        }
    }

    public PooledBinding? Find(Guid bindingId, PoolReplicaId replicaId) =>
        bindings.TryGetValue(bindingId, out var binding) && binding.ReplicaId == replicaId && !binding.StartAbandoned ? binding : null;

    public PooledBinding? Find(Guid bindingId) =>
        bindings.TryGetValue(bindingId, out var binding) && !binding.StartAbandoned ? binding : null;

    public PooledBinding? FindInstance(Guid instanceId, PoolReplicaId replicaId) =>
        instanceBindings.TryGetValue(instanceId, out var binding) && binding.ReplicaId == replicaId && !binding.StartAbandoned ? binding : null;

    public PooledBinding? FindInstance(Guid instanceId) =>
        instanceBindings.TryGetValue(instanceId, out var binding) && !binding.StartAbandoned ? binding : null;

    public IReadOnlyList<Guid> InstancesBoundTo(PoolReplicaId replicaId) =>
        instanceBindings.Values.Where(binding => binding.ReplicaId == replicaId).Select(binding => binding.SubjectId).ToList();

    private void End(PooledBinding binding)
    {
        try
        {
            binding.End();
        }
        catch (Exception exception)
        {
            LogEndedCallbackFailed(logger, exception, binding.BindingId, binding.Kind, binding.SubjectId);
        }

        RunCleanups(binding);
    }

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
                LogCleanupFailed(logger, exception, binding.BindingId, binding.Kind, binding.SubjectId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A cleanup after the binding {BindingId} of the {Kind} {SubjectId} was unbound failed.")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception, Guid bindingId, PooledBindingKind kind, Guid subjectId);

    [LoggerMessage(Level = LogLevel.Error, Message = "A callback on the end of the binding {BindingId} of the {Kind} {SubjectId} failed.")]
    private static partial void LogEndedCallbackFailed(ILogger logger, Exception exception, Guid bindingId, PooledBindingKind kind, Guid subjectId);
}
