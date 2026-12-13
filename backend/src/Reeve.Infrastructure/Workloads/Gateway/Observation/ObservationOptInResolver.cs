using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal readonly record struct ObservationCheckpointTarget(WorkloadInstanceRef Instance, Guid PluginInstanceId, long Incarnation, IAdapterObservationCheckpointSource Source);

internal readonly record struct ObservationConsumerTarget(WorkloadInstanceRef Instance, Guid PluginInstanceId, long Incarnation,
    IAdapterObservationConsumer Consumer);

internal interface IObservationOptInResolver
{
    ValueTask<ObservationOptIn> ResolveAsync(Guid instanceId, CancellationToken ct);

    ValueTask<ObservationCheckpointTarget?> ResolveCheckpointsAsync(Guid instanceId, CancellationToken ct);

    ValueTask<ObservationConsumerTarget?> ResolveConsumerAsync(Guid instanceId, CancellationToken ct);

    ValueTask<string?> ResolveWorkloadIdAsync(Guid instanceId, CancellationToken ct);
}

internal sealed class ObservationOptInResolver(
    IObservationReplicationMode replicationMode,
    IWorkloadDeviceIngestionResolver targets,
    IPluginDataFrameRouter router,
    ILogger<ObservationOptInResolver> logger) : IObservationOptInResolver
{
    internal IObservationReplicationMode ReplicationMode => replicationMode;

    private readonly ConcurrentDictionary<Guid, byte> _warned = new();

    private readonly bool _enabled =
        replicationMode.Enabled;

    public async ValueTask<ObservationCheckpointTarget?> ResolveCheckpointsAsync(Guid instanceId, CancellationToken ct)
    {
        if (!_enabled) return null;
        var target = await targets.ResolveTargetAsync(instanceId, ct).ConfigureAwait(false);
        if (target is not { ModuleInstanceId: var owner, WorkloadId: var workloadId } || owner == Guid.Empty) return null;
        if (router.ResolvePluginIncarnation(owner) is not { } loaded) return null;
        return PluginCapabilities.Of<IAdapterObservationCheckpointSource>(loaded.Plugin) is { } source
            ? new ObservationCheckpointTarget(new WorkloadInstanceRef(instanceId, workloadId), owner, loaded.Number, source)
            : null;
    }

    public async ValueTask<ObservationConsumerTarget?> ResolveConsumerAsync(Guid instanceId, CancellationToken ct)
    {
        if (!_enabled) return null;
        var target = await targets.ResolveTargetAsync(instanceId, ct).ConfigureAwait(false);
        if (target is not { ModuleInstanceId: var owner, WorkloadId: var workloadId } || owner == Guid.Empty) return null;
        if (router.ResolvePluginIncarnation(owner) is not { } loaded) return null;
        return PluginCapabilities.Of<IAdapterObservationConsumer>(loaded.Plugin) is { } consumer
            ? new ObservationConsumerTarget(new WorkloadInstanceRef(instanceId, workloadId), owner, loaded.Number, consumer)
            : null;
    }

    public async ValueTask<string?> ResolveWorkloadIdAsync(Guid instanceId, CancellationToken ct)
    {
        var target = await targets.ResolveTargetAsync(instanceId, ct).ConfigureAwait(false);
        return target is { WorkloadId: { Length: > 0 } workloadId } ? workloadId : null;
    }

    public async ValueTask<ObservationOptIn> ResolveAsync(Guid instanceId, CancellationToken ct)
    {
        if (!_enabled) return ObservationOptIn.Off;
        var target = await targets.ResolveTargetAsync(instanceId, ct).ConfigureAwait(false);
        if (target is not { ModuleInstanceId: var owner, ModuleId: var moduleId } || owner == Guid.Empty) return ObservationOptIn.Off;
        if (router.IsSingleCopy(owner)) return ObservationOptIn.Off;
        if (router.ResolveObservationConsumer(owner) is not { } consumer) return ObservationOptIn.Off;

        try
        {
            var optIn = ObservationOptIn.From(consumer.ObservedDataKinds, consumer.ObservedTelemetry, moduleId,
                router.GetPluginVersion(owner));
            _warned.TryRemove(owner, out _);
            return optIn;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_warned.TryAdd(owner, 0))
                logger.LogWarning(ex, "Plugin instance {PluginInstanceId} failed to declare its observation opt-ins; " +
                    "sessions of workload {InstanceId} replicate nothing", owner, instanceId);
            return ObservationOptIn.Off;
        }
    }
}
