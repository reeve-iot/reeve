using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal interface IPoolObservationSink
{
    void Apply(string poolId, PoolObserved observed);

    void Refuse(string poolId, IReadOnlyList<RefusedInstance> refused);

    void Lose(IReadOnlySet<string> poolIds);

    void Retain(IReadOnlySet<string> known);
}

internal sealed partial class PoolObservationApplier(Func<PluginInstanceManager> managerOf, IConfigView<PluginConfig> config, DomainMetrics metrics, ILogger<PoolObservationApplier> logger) : IPoolObservationSink
{
    private readonly ConcurrentDictionary<Guid, Recorded> recorded = new();

    private readonly ConcurrentDictionary<string, IReadOnlySet<Guid>> live = new(StringComparer.Ordinal);

    private readonly PoolObservationOrder order = new();

    private readonly Lock gate = new();

    private IReadOnlySet<string> lost = new HashSet<string>(StringComparer.Ordinal);

    public void Apply(string poolId, PoolObserved observed)
    {
        var resyncs = new List<Resync>();
        lock (gate)
        {
            if (order.Admits(poolId, observed.Stamp))
            {
                Adopt(poolId, observed, resyncs);
            }
        }

        var manager = managerOf();
        foreach (var resync in resyncs)
        {
            _ = ResyncWhenDueAsync(manager, resync);
        }
    }

    public void Retain(IReadOnlySet<string> known)
    {
        lock (gate)
        {
            order.Retain(known);
            foreach (var gone in live.Keys.Where(poolId => !known.Contains(poolId)).ToList())
            {
                live.TryRemove(gone, out _);
            }
        }
    }

    public void Lose(IReadOnlySet<string> poolIds)
    {
        lock (gate)
        {
            LoseAll(poolIds);
        }
    }

    public void Refuse(string poolId, IReadOnlyList<RefusedInstance> refused)
    {
        lock (gate)
        {
            RefuseAll(poolId, refused);
        }
    }

    private void Adopt(string poolId, PoolObserved observed, List<Resync> resyncs)
    {
        var manager = managerOf();
        var seen = observed.Instances.Select(instance => instance.InstanceId).ToHashSet();
        live[poolId] = observed.Instances
            .Where(instance => instance.State is InstanceState.Starting or InstanceState.Running)
            .Select(instance => instance.InstanceId)
            .ToHashSet();
        foreach (var instance in observed.Instances)
        {
            var typeId = TypeOf(instance.InstanceId);
            if (typeId is not null)
            {
                Settle(manager, poolId, instance, typeId, resyncs);
            }
        }

        foreach (var (instanceId, gone) in recorded.Where(pair => pair.Value.PoolId == poolId && pair.Value.Phase != Phase.Refused && !seen.Contains(pair.Key)).ToList())
        {
            Forget(manager, instanceId, gone);
            recorded.TryRemove(instanceId, out _);
        }
    }

    private void LoseAll(IReadOnlySet<string> poolIds)
    {
        lost = poolIds;
        var manager = managerOf();
        foreach (var (id, before) in recorded.Where(pair => poolIds.Contains(pair.Value.PoolId) && pair.Value.Phase is Phase.Starting or Phase.Running or Phase.Stopping).ToList())
        {
            manager.FaultedPlugins[id] = new StandingFault(before.TypeId, PooledProxies.PoolUnreachable, before.PoolId);
            manager.SupervisorStates[id] = SupervisorState.PoolUnreachable;
            manager.RuntimeRecords.SetFinal(id, before.TypeId, null, InstanceStatus.Faulted);
            recorded[id] = new Recorded(before.PoolId, before.TypeId, Phase.Unreachable, before.Incarnation, PooledProxies.PoolUnreachable);
        }
    }

    private void RefuseAll(string poolId, IReadOnlyList<RefusedInstance> refused)
    {
        var manager = managerOf();
        var listed = refused.Select(instance => instance.InstanceId).ToHashSet();
        var running = live.GetValueOrDefault(poolId) ?? new HashSet<Guid>();
        foreach (var instance in refused.Where(instance => !running.Contains(instance.InstanceId)))
        {
            var before = recorded.GetValueOrDefault(instance.InstanceId);
            manager.FaultedPlugins[instance.InstanceId] = new StandingFault(instance.PluginTypeId, instance.Text);
            manager.SupervisorStates[instance.InstanceId] = SupervisorState.Refused;
            if (before is not { Phase: Phase.Refused } || before.Message != instance.Text)
            {
                manager.RuntimeRecords.SetFinal(instance.InstanceId, instance.PluginTypeId, null, InstanceStatus.Faulted);
                manager.RuntimeRecords.RecordOccurrence(instance.PluginTypeId, new FaultSubject.Instance(instance.InstanceId), null, instance.Text);
            }

            recorded[instance.InstanceId] = new Recorded(poolId, instance.PluginTypeId, Phase.Refused, 0, instance.Text);
        }

        foreach (var (instanceId, healed) in recorded.Where(pair => pair.Value.PoolId == poolId && pair.Value.Phase == Phase.Refused && (!listed.Contains(pair.Key) || running.Contains(pair.Key))).ToList())
        {
            Forget(manager, instanceId, healed);
            recorded.TryRemove(instanceId, out _);
        }
    }

    private void Settle(PluginInstanceManager manager, string poolId, ObservedInstance instance, string typeId, List<Resync> resyncs)
    {
        var id = instance.InstanceId;
        var before = recorded.GetValueOrDefault(id);
        if (before is { Phase: Phase.Unreachable } && lost.Contains(poolId) && instance.State is InstanceState.Starting or InstanceState.Running)
        {
            return;
        }

        PublishState(manager, id, SupervisorStates.Of(instance.State));
        recorded[id] = instance.State switch
        {
            InstanceState.Running observedRunning => OnRunning(manager, poolId, id, typeId, observedRunning, before, resyncs),
            InstanceState.Failed failed => OnFailed(manager, poolId, id, typeId, failed, before),
            InstanceState.Starting => OnStarting(manager, poolId, id, typeId, before),
            InstanceState.Stopped => OnStopped(manager, poolId, id, typeId, before),
            InstanceState.Stopping => before ?? new Recorded(poolId, typeId, Phase.Stopping, 0, null),
            _ => throw new InvalidOperationException($"The instance state {instance.State.GetType().Name} is not a known case."),
        };
    }

    private static void PublishState(PluginInstanceManager manager, Guid id, SupervisorState? state)
    {
        if (state is { } published)
        {
            manager.SupervisorStates[id] = published;
        }
        else
        {
            manager.SupervisorStates.TryRemove(id, out _);
        }
    }

    private void Forget(PluginInstanceManager manager, Guid instanceId, Recorded gone)
    {
        manager.FaultedPlugins.TryRemove(instanceId, out _);
        manager.SupervisorStates.TryRemove(instanceId, out _);
        if (TypeOf(instanceId) is null)
        {
            manager.RuntimeRecords.Remove(instanceId);
        }
        else
        {
            manager.RuntimeRecords.SetFinal(instanceId, gone.TypeId, null, InstanceStatus.Stopped);
        }

        if (gone.Phase != Phase.Refused)
        {
            manager.RuntimeRecords.NoteStopCompleted(instanceId);
            RetireIngestion(manager, instanceId);
        }
    }

    private Recorded OnRunning(PluginInstanceManager manager, string poolId, Guid id, string typeId, InstanceState.Running running, Recorded? before, List<Resync> resyncs)
    {
        manager.FaultedPlugins.TryRemove(id, out _);
        if (before is { Phase: Phase.Running } && before.Incarnation == running.Incarnation)
        {
            return before;
        }

        if (before is { Phase: Phase.Unreachable } && before.Incarnation == running.Incarnation)
        {
            manager.RuntimeRecords.SetFinal(id, typeId, VersionOf(running), InstanceStatus.Running);
            resyncs.Add(new Resync(id, ResumeIngestion(manager, id)));
            return new Recorded(poolId, typeId, Phase.Running, running.Incarnation, null);
        }

        manager.NoteStarted(id);
        var version = VersionOf(running);
        manager.RuntimeRecords.SetFinal(id, typeId, version, InstanceStatus.Running);
        LogRunning(logger, id, typeId);
        _ = ResumeIngestion(manager, id);
        resyncs.Add(new Resync(id, Task.FromResult(true)));
        return new Recorded(poolId, typeId, Phase.Running, running.Incarnation, null);
    }

    private static string? VersionOf(InstanceState.Running running) =>
        PluginVersionText.WithoutBuildMetadata(JsonSerializer.Deserialize(running.Facts.Span, PoolPluginJson.Default.InstanceFacts)?.PluginVersion);

    private Recorded OnFailed(PluginInstanceManager manager, string poolId, Guid id, string typeId, InstanceState.Failed failed, Recorded? before)
    {
        manager.FaultedPlugins[id] = new StandingFault(typeId, failed.Fault.Message);
        if (before is { Phase: Phase.Failed } && before.Message == failed.Fault.Message)
        {
            return before;
        }

        LogFailed(logger, id, typeId, failed.Fault.Code, failed.Fault.Message);
        metrics.RecordPluginError(typeId, failed.Fault.Code);
        manager.RuntimeRecords.SetFinal(id, typeId, null, InstanceStatus.Faulted);
        manager.RuntimeRecords.RecordOccurrence(typeId, new FaultSubject.Instance(id), null, failed.Fault.Message);
        return new Recorded(poolId, typeId, Phase.Failed, 0, failed.Fault.Message);
    }

    private static Recorded OnStarting(PluginInstanceManager manager, string poolId, Guid id, string typeId, Recorded? before)
    {
        if (before is not { Phase: Phase.Starting })
        {
            manager.RuntimeRecords.SetStarting(id, typeId);
        }

        return new Recorded(poolId, typeId, Phase.Starting, 0, null);
    }

    private static Recorded OnStopped(PluginInstanceManager manager, string poolId, Guid id, string typeId, Recorded? before)
    {
        manager.FaultedPlugins.TryRemove(id, out _);
        if (before is not { Phase: Phase.Stopped })
        {
            manager.RuntimeRecords.SetFinal(id, typeId, null, InstanceStatus.Stopped);
            manager.RuntimeRecords.NoteStopCompleted(id);
            RetireIngestion(manager, id);
        }

        return new Recorded(poolId, typeId, Phase.Stopped, 0, null);
    }

    private static Task<bool> ResumeIngestion(PluginInstanceManager manager, Guid id) => manager.WorkloadIngestion.TryActivateAsync(id).AsTask();

    private static async Task ResyncWhenDueAsync(PluginInstanceManager manager, Resync resync)
    {
        if (await resync.Due.ConfigureAwait(false))
        {
            await manager.RequestSessionResyncAsync(resync.InstanceId).ConfigureAwait(false);
        }
    }

    private static void RetireIngestion(PluginInstanceManager manager, Guid id) =>
        _ = manager.WorkloadIngestion.RetireAsync(id, blockFutureResolutions: false).AsTask();

    private string? TypeOf(Guid instanceId) =>
        config.TryGet()?.Instances.Rows.GetValueOrDefault(instanceId)?.PluginTypeId;

    private enum Phase
    {
        Starting,
        Running,
        Failed,
        Stopping,
        Stopped,
        Refused,
        Unreachable,
    }

    private readonly record struct Resync(Guid InstanceId, Task<bool> Due);

    private sealed record Recorded(string PoolId, string TypeId, Phase Phase, long Incarnation, string? Message);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} ({PluginTypeId}) failed in its pool ({Code}): {Message}")]
    private static partial void LogFailed(ILogger logger, Guid instanceId, string pluginTypeId, string code, string message);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} ({PluginTypeId}) runs in its pool.")]
    private static partial void LogRunning(ILogger logger, Guid instanceId, string pluginTypeId);
}
