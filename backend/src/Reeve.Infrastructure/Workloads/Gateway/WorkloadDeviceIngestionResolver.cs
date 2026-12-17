using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class WorkloadDeviceIngestionResolver : IWorkloadDeviceIngestionResolver, IAsyncDisposable
{
    private readonly IServiceScopeFactory scopeFactory;
    private readonly InfrastructureDeviceStateFeed deviceStateFeed;
    private readonly InfrastructureTypedDeviceStateFeed typedDeviceStateFeed;
    private readonly InfrastructureDeviceEventFeed deviceEventFeed;
    private readonly ISystemClock systemClock;
    private readonly ILoggerFactory loggerFactory;
    private readonly ILogger<WorkloadDeviceIngestionResolver> logger;
    private readonly IPluginDeviceOwnershipIndex ownershipIndex;

    private readonly ConcurrentDictionary<Guid, Lazy<LeasedWorkloadDeviceEventSink>> sinks = new();

    private readonly ConcurrentDictionary<Guid, (Guid ModuleInstanceId, string ModuleId, string WorkloadId)> instanceOwners = new();

    private long lastMissingRowWarningTick;
    private readonly ConcurrentDictionary<Guid, byte> retiredInstances = new();
    private readonly ConcurrentDictionary<Guid, long> lifecycleGenerations = new();
    private int disposed;
    internal Action<Guid>? BeforeSinkValueForTesting { get; set; }
    internal int CachedSinkCount => sinks.Count;

    public WorkloadDeviceIngestionResolver(
        IServiceScopeFactory scopeFactory,
        InfrastructureDeviceStateFeed deviceStateFeed,
        InfrastructureTypedDeviceStateFeed typedDeviceStateFeed,
        InfrastructureDeviceEventFeed deviceEventFeed,
        ISystemClock systemClock,
        ILoggerFactory loggerFactory,
        IPluginDeviceOwnershipIndex ownershipIndex)
    {
        this.scopeFactory = scopeFactory;
        this.deviceStateFeed = deviceStateFeed;
        this.typedDeviceStateFeed = typedDeviceStateFeed;
        this.deviceEventFeed = deviceEventFeed;
        this.systemClock = systemClock;
        this.loggerFactory = loggerFactory;
        this.logger = loggerFactory.CreateLogger<WorkloadDeviceIngestionResolver>();
        this.ownershipIndex = ownershipIndex;
    }

    public async ValueTask<IDeviceEventSink?> ResolveAsync(Guid workloadInstanceId, CancellationToken cancellationToken = default)
    {
        var target = await ResolveTargetAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
        return target?.Sink;
    }

    public async ValueTask<WorkloadIngestionTarget?> ResolveTargetAsync(Guid workloadInstanceId, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref disposed) != 0) return null;
        if (!instanceOwners.TryGetValue(workloadInstanceId, out var owner))
        {
            var resolved = await ResolveOwnerFromRepositoryAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
            if (resolved is null)
            {
                return null;
            }

            var generation = GetGeneration(resolved.Value.ModuleInstanceId);
            if (retiredInstances.ContainsKey(resolved.Value.ModuleInstanceId) || Volatile.Read(ref disposed) != 0) return null;
            owner = instanceOwners.GetOrAdd(workloadInstanceId, resolved.Value);
            if (generation != GetGeneration(owner.ModuleInstanceId))
            {
                instanceOwners.TryRemove(new KeyValuePair<Guid, (Guid ModuleInstanceId, string ModuleId, string WorkloadId)>(workloadInstanceId, owner));
                return null;
            }
        }

        var expectedGeneration = GetGeneration(owner.ModuleInstanceId);
        if (retiredInstances.ContainsKey(owner.ModuleInstanceId) || Volatile.Read(ref disposed) != 0) return null;
        var sinkEntry = GetOrBuildSink(owner);
        BeforeSinkValueForTesting?.Invoke(owner.ModuleInstanceId);
        var sink = sinkEntry.Value;
        if (expectedGeneration != GetGeneration(owner.ModuleInstanceId) || retiredInstances.ContainsKey(owner.ModuleInstanceId))
        {
            sinks.TryRemove(new KeyValuePair<Guid, Lazy<LeasedWorkloadDeviceEventSink>>(owner.ModuleInstanceId, sinkEntry));
            await sink.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        return new WorkloadIngestionTarget(sink, owner.ModuleInstanceId, owner.ModuleId, owner.WorkloadId);
    }

    public async ValueTask RetirePluginInstanceAsync(Guid moduleInstanceId, bool blockFutureResolutions = true)
    {
        Lazy<LeasedWorkloadDeviceEventSink>? lazy;
        BumpGeneration(moduleInstanceId);
        var hasCachedOwner = instanceOwners.Values.Any(owner => owner.ModuleInstanceId == moduleInstanceId);
        var hasCachedSink = sinks.ContainsKey(moduleInstanceId);
        if (blockFutureResolutions || hasCachedOwner || hasCachedSink)
            retiredInstances.TryAdd(moduleInstanceId, 0);
        foreach (var pair in instanceOwners)
        {
            if (pair.Value.ModuleInstanceId == moduleInstanceId)
                instanceOwners.TryRemove(new KeyValuePair<Guid, (Guid ModuleInstanceId, string ModuleId, string WorkloadId)>(pair.Key, pair.Value));
        }
        sinks.TryRemove(moduleInstanceId, out lazy);

        if (lazy is { IsValueCreated: true })
            await lazy.Value.DisposeAsync().ConfigureAwait(false);
    }

    public long LifecycleGenerationOf(Guid moduleInstanceId) => GetGeneration(moduleInstanceId);

    public ValueTask<bool> TryActivatePluginInstanceAsync(Guid moduleInstanceId)
    {
        if (!retiredInstances.ContainsKey(moduleInstanceId))
            return ValueTask.FromResult(false);
        BumpGeneration(moduleInstanceId);
        return ValueTask.FromResult(retiredInstances.TryRemove(moduleInstanceId, out _));
    }

    public ValueTask ActivatePluginInstanceAsync(Guid moduleInstanceId)
    {
        BumpGeneration(moduleInstanceId);
        retiredInstances.TryRemove(moduleInstanceId, out _);
        return ValueTask.CompletedTask;
    }

    public async ValueTask ForgetPluginInstanceAsync(Guid moduleInstanceId)
    {
        Lazy<LeasedWorkloadDeviceEventSink>? lazy;
        BumpGeneration(moduleInstanceId);
        retiredInstances.TryRemove(moduleInstanceId, out _);
        foreach (var pair in instanceOwners)
        {
            if (pair.Value.ModuleInstanceId == moduleInstanceId)
                instanceOwners.TryRemove(new KeyValuePair<Guid, (Guid ModuleInstanceId, string ModuleId, string WorkloadId)>(pair.Key, pair.Value));
        }
        sinks.TryRemove(moduleInstanceId, out lazy);

        if (lazy is { IsValueCreated: true })
            await lazy.Value.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask<Guid?> FindStoppedOwnerAsync(Guid workloadInstanceId, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref disposed) != 0) return null;
        var owner = await ResolveOwnerFromRepositoryAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
        return owner is { } resolved && retiredInstances.ContainsKey(resolved.ModuleInstanceId) ? resolved.ModuleInstanceId : null;
    }

    private Lazy<LeasedWorkloadDeviceEventSink> GetOrBuildSink((Guid ModuleInstanceId, string ModuleId, string WorkloadId) owner)
    {
        var lazy = sinks.GetOrAdd(owner.ModuleInstanceId, static (id, args) => new Lazy<LeasedWorkloadDeviceEventSink>(
            () =>
            {
                using var scope = args.self.scopeFactory.CreateScope();
                var ingestViewCache = scope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>();
                return new LeasedWorkloadDeviceEventSink(new InfrastructureDeviceEventSink(
                    id,
                    args.self.scopeFactory,
                    ingestViewCache,
                    args.self.deviceStateFeed,
                    args.self.typedDeviceStateFeed,
                    args.self.deviceEventFeed,
                    args.self.systemClock,
                    args.self.loggerFactory.CreateLogger<InfrastructureDeviceEventSink>(),
                    args.pluginTypeId,
                    args.self.ownershipIndex));
            },
            LazyThreadSafetyMode.ExecutionAndPublication), (self: this, pluginTypeId: owner.ModuleId));
        return lazy;
    }

    private async ValueTask<(Guid ModuleInstanceId, string ModuleId, string WorkloadId)?> ResolveOwnerFromRepositoryAsync(
        Guid workloadInstanceId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>();
        var instance = await repository.GetByIdAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null)
        {
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref lastMissingRowWarningTick);
            if ((last == 0 || now - last >= 60_000)
                && Interlocked.CompareExchange(ref lastMissingRowWarningTick, now, last) == last)
            {
                logger.LogWarning(
                    "No workload instance row for session {WorkloadInstanceId}; cannot attribute its telemetry to a "
                    + "plugin instance — telemetry for this session is being lost. This should not happen (the gateway "
                    + "token is minted after the row persists). Suppressing further missing-row warnings.",
                    workloadInstanceId);
            }

            return null;
        }

        if (instance.State == WorkloadInstanceState.Terminating
            || Reeve.Infrastructure.Applications.ApplicationTypeCatalog.IsApplicationTypeId(instance.GroupId))
            return null;

        return (instance.GroupInstanceId, instance.GroupId, instance.WorkloadId);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        foreach (var id in sinks.Keys)
        {
            try
            {
                await RetirePluginInstanceAsync(id).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error disposing a workload device-ingestion sink.");
            }
        }

        sinks.Clear();
        instanceOwners.Clear();
        Interlocked.Exchange(ref lastMissingRowWarningTick, 0);
        retiredInstances.Clear();
    }

    private long GetGeneration(Guid id) => lifecycleGenerations.GetOrAdd(id, 0);
    private void BumpGeneration(Guid id) => lifecycleGenerations.AddOrUpdate(id, 1, static (_, value) => unchecked(value + 1));
}

internal sealed class LeasedWorkloadDeviceEventSink(IDeviceEventSink inner) : IDeviceEventSink, IAsyncDisposable,
    Reeve.Infrastructure.Plugins.ISourceTimedDeviceStateSink, Reeve.Infrastructure.Plugins.IContributedDeviceEventSink
{
    private readonly object sync = new();
    private int inFlight;
    private int retiring;
    private TaskCompletionSource? drained;
    private bool TryEnter(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (retiring != 0) return false;
            inFlight++;
            return true;
        }
    }
    private void Exit()
    {
        TaskCompletionSource? completion = null;
        lock (sync)
        {
            if (--inFlight == 0 && retiring != 0) completion = drained;
        }
        completion?.TrySetResult();
    }
    private async Task AwaitAndExitAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        finally { Exit(); }
    }
    private Task InvokeAsync<TState>(TState state, Func<IDeviceEventSink, TState, Task> invoke, CancellationToken ct)
    {
        if (!TryEnter(ct)) return Task.CompletedTask;
        Task task;
        try { ct.ThrowIfCancellationRequested(); task = invoke(inner, state); }
        catch { Exit(); throw; }
        return task.IsCompleted ? CompleteSynchronously(task) : AwaitAndExitAsync(task);
    }
    private Task CompleteSynchronously(Task task) { Exit(); return task; }
    public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken) => InvokeAsync((device, cancellationToken), static (sink, value) => sink.DeviceDiscoveredAsync(value.device, value.cancellationToken), cancellationToken);
    public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken) => InvokeAsync((deviceSourceId, cancellationToken), static (sink, value) => sink.DeviceRemovedAsync(value.deviceSourceId, value.cancellationToken), cancellationToken);
    public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken) => InvokeAsync((deviceSourceId, stateJson, cancellationToken), static (sink, value) => sink.DeviceStateChangedAsync(value.deviceSourceId, value.stateJson, value.cancellationToken), cancellationToken);
    public Task DeviceStateChangedAsync(string deviceSourceId, Reeve.Contracts.Devices.Canonical.CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken) => InvokeAsync((deviceSourceId, state, rawVendorPayload, cancellationToken), static (sink, value) => sink.DeviceStateChangedAsync(value.deviceSourceId, value.state, value.rawVendorPayload, value.cancellationToken), cancellationToken);
    public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken) => InvokeAsync((deviceSourceId, online, cancellationToken), static (sink, value) => sink.DeviceAvailabilityChangedAsync(value.deviceSourceId, value.online, value.cancellationToken), cancellationToken);
    public Task DeviceCapabilitiesChangedAsync(string deviceSourceId, Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor descriptor, CancellationToken cancellationToken) => InvokeAsync((deviceSourceId, descriptor, cancellationToken), static (sink, value) => sink.DeviceCapabilitiesChangedAsync(value.deviceSourceId, value.descriptor, value.cancellationToken), cancellationToken);
    public Task DeviceEventOccurredAsync(string deviceSourceId, Reeve.Contracts.DeviceEventOccurredEvent ev, string? raw = null, DateTimeOffset? at = null, CancellationToken cancellationToken = default) => InvokeAsync((deviceSourceId, ev, raw, at, cancellationToken), static (sink, value) => sink.DeviceEventOccurredAsync(value.deviceSourceId, value.ev, value.raw, value.at, value.cancellationToken), cancellationToken);
    Task Reeve.Infrastructure.Plugins.ISourceTimedDeviceStateSink.DeviceStateChangedAsync(string deviceSourceId, string stateJson, DateTimeOffset? sourceObservedAtUtc, CancellationToken cancellationToken) =>
        InvokeAsync((deviceSourceId, stateJson, sourceObservedAtUtc, cancellationToken), static (sink, value) => ((Reeve.Infrastructure.Plugins.ISourceTimedDeviceStateSink)sink).DeviceStateChangedAsync(value.deviceSourceId, value.stateJson, value.sourceObservedAtUtc, value.cancellationToken), cancellationToken);
    Task Reeve.Infrastructure.Plugins.IContributedDeviceEventSink.ContributeEventOntoDeviceAsync(Guid logicalDeviceId, Reeve.Contracts.DeviceEventOccurredEvent ev, DateTimeOffset? observedAt, CancellationToken cancellationToken) =>
        InvokeAsync((logicalDeviceId, ev, observedAt, cancellationToken), static (sink, value) => ((Reeve.Infrastructure.Plugins.IContributedDeviceEventSink)sink).ContributeEventOntoDeviceAsync(value.logicalDeviceId, value.ev, value.observedAt, value.cancellationToken), cancellationToken);
    public async ValueTask DisposeAsync()
    {
        Task drain;
        lock (sync)
        {
            if (retiring != 0) return;
            retiring = 1;
            drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (inFlight == 0) drained.TrySetResult();
            drain = drained.Task;
        }
        await drain.ConfigureAwait(false);
        await ((IAsyncDisposable)inner).DisposeAsync().ConfigureAwait(false);
    }
}
