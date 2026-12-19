using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed class PooledProxies(PluginRegistry registry, Func<GrainPoolCallers> callers, IClusterGenerations generations, TimeProvider time) : IRemotePlugins
{
    private readonly Lock gate = new();
    public const string PoolUnreachable = "pool unreachable";

    private IReadOnlyList<PooledFeedTarget> feedTargets = [];
    private readonly Dictionary<Guid, Held> held = [];
    private readonly Dictionary<Guid, (string PoolId, InstanceState State)> states = [];
    private readonly List<(Guid InstanceId, long Floor, TaskCompletionSource<PooledStart> Signal)> waiting = [];
    private readonly Dictionary<string, long> observedAt = new(StringComparer.Ordinal);
    private readonly PoolObservationOrder order = new();
    private readonly List<(string PoolId, long Generation, TaskCompletionSource Signal)> generationWaiting = [];

    public bool TableKnown => true;

    public IReadOnlyList<PooledFeedTarget> FeedTargets => Volatile.Read(ref feedTargets);

    public void Apply(string poolId, PoolObserved observed)
    {
        var running = observed.Instances
            .Select(instance => (instance.InstanceId, State: instance.State as InstanceState.Running))
            .Where(instance => instance.State is not null)
            .ToDictionary(instance => instance.InstanceId, instance => instance.State!);
        lock (gate)
        {
            if (!order.Admits(poolId, observed.Stamp))
            {
                return;
            }

            foreach (var gone in states.Where(pair => pair.Value.PoolId == poolId).Select(pair => pair.Key).ToList())
            {
                states.Remove(gone);
            }

            foreach (var instance in observed.Instances)
            {
                states[instance.InstanceId] = (poolId, instance.State);
            }

            foreach (var gone in held.Where(pair => pair.Value.PoolId == poolId && !running.ContainsKey(pair.Key)).Select(pair => pair.Key).ToList())
            {
                Drop(gone);
            }

            foreach (var (instanceId, state) in running)
            {
                Keep(poolId, instanceId, state);
            }

            RefreshFeedTargets();
            observedAt[poolId] = Math.Max(observedAt.GetValueOrDefault(poolId), observed.Generation);
            foreach (var waiter in waiting.ToList())
            {
                if (Settled(waiter.InstanceId, waiter.Floor) is { } settled)
                {
                    waiting.Remove(waiter);
                    waiter.Signal.TrySetResult(settled);
                }
            }

            foreach (var waiter in generationWaiting.Where(waiter => waiter.PoolId == poolId && waiter.Generation <= observed.Generation).ToList())
            {
                generationWaiting.Remove(waiter);
                waiter.Signal.TrySetResult();
            }
        }
    }

    public void Retain(IReadOnlySet<string> known)
    {
        lock (gate)
        {
            foreach (var gone in held.Where(pair => !known.Contains(pair.Value.PoolId)).Select(pair => pair.Key).ToList())
            {
                Drop(gone);
            }

            foreach (var gone in states.Where(pair => !known.Contains(pair.Value.PoolId)).Select(pair => pair.Key).ToList())
            {
                states.Remove(gone);
            }

            foreach (var gone in observedAt.Keys.Where(poolId => !known.Contains(poolId)).ToList())
            {
                observedAt.Remove(gone);
            }

            order.Retain(known);
            RefreshFeedTargets();
        }
    }

    public void Reach(IReadOnlySet<string> connected)
    {
        lock (gate)
        {
            foreach (var proxy in held.Values)
            {
                proxy.Instance.Reach(connected.Contains(proxy.PoolId));
            }
        }
    }

    public IReadOnlyList<ConnectedPool> Settling(IReadOnlyList<ConnectedPool> connected)
    {
        lock (gate)
        {
            var settling = states.Values
                .Where(entry => entry.State is InstanceState.Starting or InstanceState.Stopping)
                .Select(entry => entry.PoolId)
                .ToHashSet(StringComparer.Ordinal);
            return [.. connected.Where(pool => settling.Contains(pool.PoolId))];
        }
    }

    public bool IsRunning(Guid instanceId)
    {
        lock (gate)
        {
            return held.TryGetValue(instanceId, out var found) && found.Instance.Reachable;
        }
    }

    public Task<PooledStart> WhenStartedAsync(Guid instanceId, long floor, CancellationToken cancellationToken)
    {
        TaskCompletionSource<PooledStart> signal;
        lock (gate)
        {
            if (Settled(instanceId, floor) is { } settled)
            {
                return Task.FromResult(settled);
            }

            signal = new TaskCompletionSource<PooledStart>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((instanceId, floor, signal));
        }

        return AwaitAsync(signal, cancellationToken);
    }

    private PooledStart? Settled(Guid instanceId, long floor) =>
        (held.TryGetValue(instanceId, out var found) && found.Instance.Reachable, states.GetValueOrDefault(instanceId)) switch
        {
            (true, _) => new PooledStart.Running(),
            (false, (var poolId, InstanceState.Failed failed)) when observedAt.GetValueOrDefault(poolId) >= floor => new PooledStart.Failed(failed.Fault),
            _ => null,
        };

    public async Task WhenObservedAtAsync(string poolId, long generation, CancellationToken cancellationToken)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (observedAt.GetValueOrDefault(poolId) >= generation)
            {
                return;
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            generationWaiting.Add((poolId, generation, signal));
        }

        try
        {
            await signal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (gate)
            {
                generationWaiting.RemoveAll(waiter => ReferenceEquals(waiter.Signal, signal));
            }

            throw;
        }
    }

    private async Task<PooledStart> AwaitAsync(TaskCompletionSource<PooledStart> signal, CancellationToken cancellationToken)
    {
        try
        {
            return await signal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (gate)
            {
                waiting.RemoveAll(waiter => ReferenceEquals(waiter.Signal, signal));
            }

            throw;
        }
    }

    public string? PoolOf(Guid instanceId)
    {
        lock (gate)
        {
            return held.TryGetValue(instanceId, out var found) ? found.PoolId : states.TryGetValue(instanceId, out var state) ? state.PoolId : null;
        }
    }

    public InstanceState? StateOf(Guid instanceId)
    {
        lock (gate)
        {
            return states.TryGetValue(instanceId, out var found) ? found.State : null;
        }
    }

    public PluginHealthReport? HealthOf(Guid instanceId)
    {
        lock (gate)
        {
            return held.TryGetValue(instanceId, out var found) ? found.Instance.GetHealth() : StateHealth(instanceId);
        }
    }

    public IReadOnlyList<(Guid InstanceId, string PluginTypeId, string PoolId)> Running()
    {
        lock (gate)
        {
            return [.. held.Where(pair => pair.Value.Instance.Reachable).Select(pair => (pair.Key, pair.Value.Instance.PluginTypeId, pair.Value.PoolId))];
        }
    }

    public RemotePlugin? Find(Guid instanceId)
    {
        lock (gate)
        {
            return held.TryGetValue(instanceId, out var found) ? Of(instanceId, found) : null;
        }
    }

    public IReadOnlyList<RemotePlugin> All()
    {
        lock (gate)
        {
            return [.. held.Select(pair => Of(pair.Key, pair.Value))];
        }
    }

    private DateTimeOffset Now() => time.GetUtcNow();

    private PluginHealthReport? StateHealth(Guid instanceId) =>
        states.TryGetValue(instanceId, out var found)
            ? found.State switch
            {
                InstanceState.Starting => new PluginHealthReport(PluginHealthStatus.Unknown, "The instance is starting in its pool.", Now()),
                InstanceState.Stopping => new PluginHealthReport(PluginHealthStatus.Unknown, "The instance is stopping in its pool.", Now()),
                _ => null,
            }
            : null;

    private void Keep(string poolId, Guid instanceId, InstanceState.Running state)
    {
        if (held.TryGetValue(instanceId, out var current) && current.PoolId == poolId && current.Instance.Incarnation == state.Incarnation)
        {
            current.Instance.Observe(state.Health);
            return;
        }

        if (registry.FindRegistered(state.LoadedBuild.PluginTypeId)?.Factory is PooledPluginFactory factory)
        {
            Drop(instanceId);
            held[instanceId] = new Held(poolId, factory.CreateProxy(poolId, instanceId, state, callers().For(poolId), SupervisorTimings.EnsureInterval));
        }
        else
        {
            Drop(instanceId);
        }
    }

    private void RefreshFeedTargets()
    {
        List<PooledFeedTarget> targets = [];
        foreach (var (instanceId, (poolId, state)) in states)
        {
            if (state is InstanceState.Running { Feeds: { } feeds })
            {
                targets.Add(new PooledFeedTarget(instanceId, poolId, feeds, ScopeOf(feeds)));
            }
        }

        Volatile.Write(ref feedTargets, targets);
    }

    private static PluginDeviceTypeScope ScopeOf(DeviceFeeds feeds) => feeds switch
    {
        { AllTypes: true } => PluginDeviceTypeScope.AllTypes,
        { Types.Count: 0 } => PluginDeviceTypeScope.NoTypes,
        _ => PluginDeviceTypeScope.FromNames(feeds.Types),
    };

    private void Drop(Guid instanceId)
    {
        if (held.Remove(instanceId, out var gone))
        {
            gone.Instance.Retire();
        }
    }

    private RemotePlugin Of(Guid instanceId, Held found) =>
        new(instanceId, found.Instance.PluginTypeId, found.PoolId, ExposesEndpoints(found.Instance), found.Instance);

    private bool ExposesEndpoints(GrainPooledInstance instance) =>
        instance.Has(InstanceContracts.HttpEndpoint)
        && PooledGrants.Allows(generations.Current, registry.FindRegistered(instance.PluginTypeId)?.Factory, instance.PluginTypeId, PluginPermissions.HttpEndpoints);

    private sealed record Held(string PoolId, GrainPooledInstance Instance);
}

internal sealed class CompositeRemotePlugins(IRemotePlugins forwarded, IRemotePlugins supervised) : IRemotePlugins
{
    public bool TableKnown => forwarded.TableKnown;

    public RemotePlugin? Find(Guid instanceId) => supervised.Find(instanceId) ?? forwarded.Find(instanceId);

    public IReadOnlyList<RemotePlugin> All()
    {
        var own = supervised.All();
        var seen = own.Select(remote => remote.InstanceId).ToHashSet();
        return [.. own, .. forwarded.All().Where(remote => !seen.Contains(remote.InstanceId))];
    }
}
