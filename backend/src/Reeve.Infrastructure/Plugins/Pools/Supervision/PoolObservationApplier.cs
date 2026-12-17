using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal interface IPoolObservationSink
{
    void Apply(PoolObserved observed);
}

internal sealed partial class PoolObservationApplier(Func<PluginInstanceManager> managerOf, IClusterGenerations generations, ILogger<PoolObservationApplier> logger) : IPoolObservationSink
{
    [SingleNodeState("What this process last recorded of each pooled instance it saw observed. A peer replica records what it observed itself, and a restarted process records again from the first observation.")]
    private readonly ConcurrentDictionary<Guid, Recorded> recorded = new();

    public void Apply(PoolObserved observed)
    {
        var manager = managerOf();
        foreach (var instance in observed.Instances)
        {
            var typeId = TypeOf(instance.InstanceId);
            if (typeId is not null)
            {
                Settle(manager, instance, typeId);
            }
        }
    }

    private void Settle(PluginInstanceManager manager, ObservedInstance instance, string typeId)
    {
        var id = instance.InstanceId;
        var before = recorded.GetValueOrDefault(id);
        var now = instance.State switch
        {
            InstanceState.Running running => OnRunning(manager, id, typeId, running, before),
            InstanceState.Failed failed => OnFailed(manager, id, typeId, failed, before),
            InstanceState.Starting => OnStarting(manager, id, typeId, before),
            InstanceState.Stopped => OnStopped(manager, id, typeId, before),
            InstanceState.Stopping => before ?? Recorded.Nothing,
            _ => throw new InvalidOperationException($"The instance state {instance.State.GetType().Name} is not a known case."),
        };
        recorded[id] = now;
    }

    private Recorded OnRunning(PluginInstanceManager manager, Guid id, string typeId, InstanceState.Running running, Recorded? before)
    {
        manager.FaultedPlugins.TryRemove(id, out _);
        if (before is { Phase: Phase.Running } && before.Incarnation == running.Incarnation)
        {
            return before;
        }

        manager.NoteStarted(id);
        var version = JsonSerializer.Deserialize(running.Facts.Span, PoolPluginJson.Default.InstanceFacts)?.PluginVersion;
        manager.RuntimeRecords.SetFinal(id, typeId, version, InstanceStatus.Running);
        LogRunning(logger, id, typeId);
        return new Recorded(Phase.Running, running.Incarnation, null);
    }

    private Recorded OnFailed(PluginInstanceManager manager, Guid id, string typeId, InstanceState.Failed failed, Recorded? before)
    {
        manager.FaultedPlugins[id] = new StandingFault(typeId, failed.Fault.Message);
        if (before is { Phase: Phase.Failed } && before.Message == failed.Fault.Message)
        {
            return before;
        }

        manager.RuntimeRecords.SetFinal(id, typeId, null, InstanceStatus.Faulted);
        manager.RuntimeRecords.RecordOccurrence(typeId, new FaultSubject.Instance(id), null, failed.Fault.Message);
        return new Recorded(Phase.Failed, 0, failed.Fault.Message);
    }

    private static Recorded OnStarting(PluginInstanceManager manager, Guid id, string typeId, Recorded? before)
    {
        if (before is not { Phase: Phase.Starting })
        {
            manager.RuntimeRecords.SetStarting(id, typeId);
        }

        return new Recorded(Phase.Starting, 0, null);
    }

    private static Recorded OnStopped(PluginInstanceManager manager, Guid id, string typeId, Recorded? before)
    {
        manager.FaultedPlugins.TryRemove(id, out _);
        if (before is not { Phase: Phase.Stopped })
        {
            manager.RuntimeRecords.SetFinal(id, typeId, null, InstanceStatus.Stopped);
        }

        return new Recorded(Phase.Stopped, 0, null);
    }

    private string? TypeOf(Guid instanceId) =>
        generations.Current?.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Rows.GetValueOrDefault(instanceId)?.PluginTypeId;

    private enum Phase
    {
        Nothing,
        Starting,
        Running,
        Failed,
        Stopped,
    }

    private sealed record Recorded(Phase Phase, long Incarnation, string? Message)
    {
        public static readonly Recorded Nothing = new(Phase.Nothing, 0, null);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} ({PluginTypeId}) runs in its pool.")]
    private static partial void LogRunning(ILogger logger, Guid instanceId, string pluginTypeId);
}
