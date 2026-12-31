using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Application.Onboarding;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;

using ContractDeviceCapabilityDto = Reeve.Contracts.Devices.DeviceCapabilityDto;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;
using CanonicalDevice = Reeve.Contracts.Devices.Canonical.CanonicalDevice;
using CapabilityAvailabilityDescriptor = Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor;
using CanonicalCapabilityStateValue = Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using FeedKey = Reeve.Infrastructure.Plugins.DeviceIngestQueue.FeedKey;
using QueuedFeedPublish = Reeve.Infrastructure.Plugins.DeviceIngestQueue.QueuedFeedPublish;
using StateReadingOrigin = Reeve.Infrastructure.Plugins.DeviceStateTelemetry.StateReadingOrigin;

namespace Reeve.Infrastructure.Plugins;

public interface IRedescribeDeviceEventSink
{
    Task<DeviceModelGateResult?> DeviceRedescribedAsync(TypedDiscoveredDevice device, Guid? jobId, CancellationToken cancellationToken,
        IReadOnlyList<string>? replacedSourceIds = null);
}

public sealed partial class InfrastructureDeviceEventSink : IDeviceEventSink, IRedescribeDeviceEventSink, IContributedDeviceEventSink, ISourceTimedDeviceStateSink, IAsyncDisposable
{
    private readonly Guid instanceId;
    private readonly IServiceScopeFactory serviceScopeFactory;
    private readonly InfrastructureDeviceStateFeed deviceStateFeed;
    private readonly InfrastructureTypedDeviceStateFeed typedDeviceStateFeed;
    private readonly DeviceEventEdgePublisher edgePublisher;
    private readonly ISystemClock systemClock;
    private readonly ILogger<InfrastructureDeviceEventSink> logger;
    private readonly string pluginTypeId;
    private readonly AutomationFreshnessOptions freshness;
    private readonly TelemetryIngestOptions telemetryIngest;
    private readonly DeviceIngestOptions deviceIngest;
    private readonly DeviceReportRejectionAlerts reportRejections;

    private readonly DeviceIngestQueue _ingestQueue;
    private readonly WaitingSourceSwitches _switches;
    private readonly RealtimePushQueueBudget _realtimeBudget;
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;
    private readonly Task _processingTask;

    internal static readonly TimeSpan EndingBound = TimeSpan.FromSeconds(5);
    private const int RealtimePushCapacity = 10000;
    private const int RealtimeLogicalDevicePushBytes = 4096;
    private const int RealtimeCanonicalValueBytes = 128;
    private readonly RealtimePushQueue _realtimePushes;
    private readonly Task _feedMirrorTask;

    internal int ParkedLoopCount => _ingestQueue.ParkedLoopCount;

    internal int PendingStateUpdateCount => _ingestQueue.PendingCount + _realtimePushes.Pending;

    internal int PendingRealtimePushCount => _realtimePushes.Pending;

    internal long QueuedStateBytes => _ingestQueue.QueuedStateBytes;
    internal int UnreadStateUpdateCount => _ingestQueue.UnreadStateUpdateCount;
    internal long QueuedFeedBytes => _ingestQueue.QueuedFeedBytes;
    internal int LatestStateSequenceCount => _ingestQueue.LatestStateSequenceCount;
    internal long DroppedUpdateCount => _ingestQueue.DroppedUpdateCount;
    internal HistoryWriter History
    {
        get
        {
            using var scope = serviceScopeFactory.CreateScope();
            return scope.ServiceProvider.GetRequiredService<HistoryWriter>();
        }
    }
    internal Action<string, string, bool>? ProcessedStateUpdateObserver { get; set; }
    internal Func<CancellationToken, Task>? BeforeProcessBatchAsync { get; set; }
    internal Func<CancellationToken, Task>? AfterHistoryHandedOverAsync { get; set; }

    private readonly StripedAsyncLock _deviceLocks = new();
    internal StripedAsyncLock DeviceLocks => _deviceLocks;
    private SemaphoreSlim GetDeviceLock(string sourceId) => _deviceLocks.For(_sources.CanonicalSourceKey(sourceId));
    private readonly PluginSourceResolutions _sources;
    private readonly SourceHealthLedger _health;
    private readonly RepeatedAnnouncements _announcements;
    internal int KnownLogicalSourceCount => _sources.KnownLogicalSourceCount;
    internal int OfflineReportCount => _health.OfflineReportCount;
    internal int KnownAliasCount => _sources.KnownAliasCount;
    private readonly DeviceIngestViewCache _ingestViewCache;
    private readonly DeviceEventPayloadSanitiser _payloads;
    private readonly ChannelDeclarationWarnings _channelWarnings;
    private readonly DeviceStateTelemetry _telemetry;
    private readonly ConcurrentDictionary<string, byte> _collapseWithoutDescriptorWarned = new(StringComparer.Ordinal);
    private readonly CameraMotionRepeaters _motionRepeaters;
    private readonly TimeProvider _timeProvider;

    public InfrastructureDeviceEventSink(
        Guid instanceId,
        IServiceScopeFactory serviceScopeFactory,
        DeviceIngestViewCache ingestViewCache,
        InfrastructureDeviceStateFeed deviceStateFeed,
        InfrastructureTypedDeviceStateFeed typedDeviceStateFeed,
        InfrastructureDeviceEventFeed deviceEventFeed,
        ISystemClock systemClock,
        ILogger<InfrastructureDeviceEventSink> logger,
        string? pluginTypeId = null,
        IPluginDeviceOwnershipIndex? ownershipIndex = null,
        TimeProvider? timeProvider = null)
    {
        this.instanceId = instanceId;
        this.serviceScopeFactory = serviceScopeFactory;
        _ingestViewCache = ingestViewCache;
        this.deviceStateFeed = deviceStateFeed;
        this.typedDeviceStateFeed = typedDeviceStateFeed;
        edgePublisher = new DeviceEventEdgePublisher(deviceEventFeed, serviceScopeFactory, logger, $"Plugin instance {instanceId}");
        this.systemClock = systemClock;
        this.logger = logger;
        this.pluginTypeId = string.IsNullOrWhiteSpace(pluginTypeId) ? "unknown" : pluginTypeId.Trim();
        this.freshness = ResolveFreshnessOptions(serviceScopeFactory);
        this.telemetryIngest = ResolveTelemetryIngestOptions(serviceScopeFactory);
        this.deviceIngest = ResolveDeviceIngestOptions(serviceScopeFactory);
        var queueBudget = ResolveQueueBudget(serviceScopeFactory);
        _realtimeBudget = ResolveRealtimeBudget(serviceScopeFactory);
        var metrics = ResolveMetrics(serviceScopeFactory);
        reportRejections = new DeviceReportRejectionAlerts(instanceId,
            new Repairs.PluginIssueRegistry(instanceId, serviceScopeFactory, systemClock, logger, ResolveAlertBus(serviceScopeFactory)),
            ResolveOpenAlertReader(serviceScopeFactory), systemClock, logger);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _motionRepeaters = new CameraMotionRepeaters(instanceId, serviceScopeFactory, ingestViewCache, HeldMotionAsync, _timeProvider, logger);
        _sources = new PluginSourceResolutions(instanceId, ingestViewCache);
        _health = new SourceHealthLedger(ingestViewCache, _sources);
        _announcements = new RepeatedAnnouncements(ownershipIndex, ingestViewCache);
        _payloads = new DeviceEventPayloadSanitiser(instanceId, logger);
        _channelWarnings = new ChannelDeclarationWarnings(instanceId, logger);
        _telemetry = new DeviceStateTelemetry(instanceId, logger);
        _switches = new WaitingSourceSwitches(instanceId, serviceScopeFactory, _timeProvider, logger);
        _ingestQueue = new DeviceIngestQueue(instanceId, this.pluginTypeId, deviceIngest, queueBudget, metrics, logger, _timeProvider);

        _feedMirrorTask = UnflowedStart.Run(() => _ingestQueue.DrainFeedMirrorLoopAsync(_cts.Token));
        _realtimePushes = new RealtimePushQueue(
            RealtimePushCapacity, deviceIngest.SinkQueueByteBudget, _realtimeBudget, deviceIngest.RealtimeProcessQueueByteBudget,
            reason => _ingestQueue.RecordQueueDrop("realtime", reason), logger, instanceId);
        _processingTask = UnflowedStart.Run(() => _ingestQueue.ProcessUpdatesLoopAsync(ProcessBatchAsync, _cts.Token));
    }

    internal void EnqueueFeedPublishForTest(string sourceId, Func<CancellationToken, Task> action, long bytes) =>
        _ingestQueue.EnqueueFeedPublishes([new QueuedFeedPublish(new FeedKey(false, sourceId), action, bytes, 0)]);

    private static Reeve.PluginAbstractions.Alerts.ISystemAlertBus? ResolveAlertBus(IServiceScopeFactory serviceScopeFactory)
    {
        using var scope = serviceScopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<Reeve.PluginAbstractions.Alerts.ISystemAlertBus>();
    }

    private static Reeve.Application.Alerts.IOpenAlertReader ResolveOpenAlertReader(IServiceScopeFactory serviceScopeFactory)
    {
        using var scope = serviceScopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<Reeve.Application.Alerts.IOpenAlertReader>() ?? new Alerts.EfOpenAlertReader(serviceScopeFactory);
    }

    private static DeviceIngestQueueBudget ResolveQueueBudget(IServiceScopeFactory serviceScopeFactory)
    {
        using var scope = serviceScopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<DeviceIngestQueueBudget>() ?? new DeviceIngestQueueBudget();
    }

    private static RealtimePushQueueBudget ResolveRealtimeBudget(IServiceScopeFactory serviceScopeFactory)
    {
        using var scope = serviceScopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<RealtimePushQueueBudget>() ?? new RealtimePushQueueBudget();
    }

    internal void EnqueueRealtimePushForTest(Func<CancellationToken, Task> push, long bytes) =>
        _realtimePushes.Enqueue(push, bytes);

    private static AutomationFreshnessOptions ResolveFreshnessOptions(IServiceScopeFactory serviceScopeFactory)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            var options = scope.ServiceProvider
                .GetService<Microsoft.Extensions.Options.IOptions<AutomationFreshnessOptions>>();
            return options?.Value ?? new AutomationFreshnessOptions();
        }
        catch
        {
            return new AutomationFreshnessOptions();
        }
    }

    private static TelemetryIngestOptions ResolveTelemetryIngestOptions(IServiceScopeFactory serviceScopeFactory)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            return scope.ServiceProvider.GetService<Microsoft.Extensions.Options.IOptions<TelemetryIngestOptions>>()?.Value
                ?? new TelemetryIngestOptions();
        }
        catch
        {
            return new TelemetryIngestOptions();
        }
    }

    private static DeviceIngestOptions ResolveDeviceIngestOptions(IServiceScopeFactory serviceScopeFactory)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            return scope.ServiceProvider.GetService<Microsoft.Extensions.Options.IOptions<DeviceIngestOptions>>()?.Value
                ?? new DeviceIngestOptions();
        }
        catch
        {
            return new DeviceIngestOptions();
        }
    }

    private static Reeve.Application.Telemetry.DomainMetrics? ResolveMetrics(IServiceScopeFactory serviceScopeFactory)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            return scope.ServiceProvider.GetService<Reeve.Application.Telemetry.DomainMetrics>();
        }
        catch
        {
            return null;
        }
    }

    public async Task DeviceEventOccurredAsync(string deviceSourceId, Reeve.Contracts.DeviceEventOccurredEvent @event, string? rawPayload = null, DateTimeOffset? observedAtUtc = null, CancellationToken cancellationToken = default)
    {
        if (RefusedAfterDispose(nameof(DeviceEventOccurredAsync))) return;
        LogPluginInstanceDeviceEvent(logger, instanceId, @event.EventType, deviceSourceId);

        if (HostOnlyDeviceEvents.IsHostOnly(@event.EventType))
        {
            logger.LogWarning("Plugin instance {InstanceId}: refused {EventType} from {SourceId}; only the host publishes it.",
                instanceId, @event.EventType, deviceSourceId);
            return;
        }

        @event = _payloads.SanitisePayload(@event, deviceSourceId);

        using var scope = serviceScopeFactory.CreateScope();
        var runtimeService = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();

        var resolution = await _sources.ResolveOwnedSourceAsync(runtimeService, deviceSourceId, cancellationToken);
        if (resolution is null)
        {
            logger.LogWarning("Plugin instance {InstanceId}: event for unknown source {SourceId} ignored.", instanceId, deviceSourceId);
            return;
        }

        await PublishOntoLogicalDeviceAsync(
            scope, resolution.LogicalDeviceId, @event, rawPayload, observedAtUtc, cancellationToken);
    }

    async Task IContributedDeviceEventSink.ContributeEventOntoDeviceAsync(
        Guid logicalDeviceId,
        Reeve.Contracts.DeviceEventOccurredEvent @event,
        DateTimeOffset? observedAtUtc,
        CancellationToken cancellationToken)
    {
        if (RefusedAfterDispose(nameof(IContributedDeviceEventSink.ContributeEventOntoDeviceAsync))) return;
        LogPluginInstanceContributedDeviceEvent(logger, instanceId, @event.EventType, logicalDeviceId);

        if (HostOnlyDeviceEvents.IsHostOnly(@event.EventType))
        {
            logger.LogWarning("Plugin instance {InstanceId}: refused contributed {EventType} onto {DeviceId}; only the host publishes it.",
                instanceId, @event.EventType, logicalDeviceId);
            return;
        }

        @event = _payloads.SanitisePayload(@event, logicalDeviceId.ToString());

        using var scope = serviceScopeFactory.CreateScope();

        await PublishOntoLogicalDeviceAsync(
            scope, logicalDeviceId, @event, rawPayload: null, observedAtUtc, cancellationToken);
    }

    private async Task PublishOntoLogicalDeviceAsync(
        IServiceScope scope,
        Guid logicalDeviceId,
        Reeve.Contracts.DeviceEventOccurredEvent @event,
        string? rawPayload,
        DateTimeOffset? observedAtUtc,
        CancellationToken cancellationToken)
    {
        if (@event.EventType == DeviceEventTypeTokens.CameraMotionDetected)
        {
            var view = await _ingestViewCache.GetAsync(logicalDeviceId, cancellationToken);
            await scope.ServiceProvider.GetRequiredService<ICameraMotionGate>()
                .OnHeartbeatAsync(logicalDeviceId, view?.DeviceType, observedAtUtc, cancellationToken);
            return;
        }

        if (@event.EventType == DeviceEventTypeTokens.CameraListening)
        {
            await scope.ServiceProvider.GetRequiredService<IBabyMonitorListeningIngest>()
                .OnListeningAsync(logicalDeviceId, @event.Payload.SoundClass, cancellationToken);
            return;
        }

        var occurredAtUtc = TelemetrySampleIdentity.NotAheadOfCapture(
            @event.OccurredAtUtc, systemClock.UtcNow, telemetryIngest.SourceTimeWindow)!.Value;
        await edgePublisher.PublishAsync(
            scope, logicalDeviceId, @event with { OccurredAtUtc = occurredAtUtc }, rawPayload, observedAtUtc, cancellationToken);
    }

    private bool RefusedAfterDispose(string member)
    {
        if (Volatile.Read(ref _disposed) == 0)
            return false;
        LogRefusedAfterDispose(logger, instanceId, member);
        return true;
    }

    private async Task FinishWaitingWorkAsync()
    {
        using var bound = new CancellationTokenSource(EndingBound, _timeProvider);
        try
        {
            await _ingestQueue.WriteWaitingStatesAsync(bound.Token);
            await _ingestQueue.PublishWaitingFeedsAsync(bound.Token);
            await _realtimePushes.SendWaitingAsync(bound.Token);
        }
        catch (OperationCanceledException)
        {
            LogWaitingWorkDropped(logger, instanceId, EndingBound, _ingestQueue.PendingStates, _ingestQueue.PendingFeedPublishes, _realtimePushes.Pending);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _motionRepeaters.DisposeAsync();
        await FinishWaitingWorkAsync();
        await _cts.CancelAsync();
        _ingestQueue.Complete();
        try
        {
            await _processingTask;
        }
        catch (OperationCanceledException)
        {
        }
        try
        {
            await _feedMirrorTask;
        }
        catch (OperationCanceledException)
        {
        }
        await _switches.AnnounceLeftAsync(EndingBound);
        await _realtimePushes.DisposeAsync();
        _ingestQueue.ReleaseQueued();
        _cts.Dispose();
    }

    public async Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken)
    {
        if (RefusedAfterDispose(nameof(DeviceDiscoveredAsync))) return;
        await DiscoverAsync(device, ModelChangeOrigin.Discovery, null, null, cancellationToken).ConfigureAwait(false);
    }

    public Task<DeviceModelGateResult?> DeviceRedescribedAsync(TypedDiscoveredDevice device, Guid? jobId, CancellationToken cancellationToken,
        IReadOnlyList<string>? replacedSourceIds = null)
        => RefusedAfterDispose(nameof(DeviceRedescribedAsync))
            ? Task.FromResult<DeviceModelGateResult?>(null)
            : DiscoverAsync(device, ModelChangeOrigin.Rediscover, jobId, replacedSourceIds, cancellationToken);

    private CollapseRequest? CollapseRequestOf(TypedDiscoveredDevice device, IReadOnlyList<string>? replacedSourceIds)
    {
        var replacements = (device.Replacements ?? []).Select(item => new CollapseReplacement(item.OldSourceId.Trim(),
            item.OldChannelSourceId, item.OldChannelNumber, item.NewSourceId.Trim(), item.NewChannelNumber)).ToList();
        var ids = (replacedSourceIds ?? []).Select(id => id.Trim()).ToList();
        return replacements.Count == 0 && ids.Count == 0 ? null : new CollapseRequest(instanceId, device.SourceId.Trim(), replacements, ids);
    }

    private async Task<DeviceModelGateResult?> DiscoverAsync(TypedDiscoveredDevice device, ModelChangeOrigin origin,
        Guid? redescribeJobId, IReadOnlyList<string>? replacedSourceIds, CancellationToken cancellationToken)
    {
        LogPluginInstanceDeviceDiscovered(logger, instanceId, device.SourceId, device.GetType().Name);

        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var runtimeService = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();
        var scopedClock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var realtimeNotifier = scope.ServiceProvider.GetRequiredService<IDeviceRealtimeNotifier>();

        var now = scopedClock.UtcNow;
        var sourceTopic = NormalizeSourceUniqueKey(device.SourceTopic, device.SourceId);
        var deviceType = GetDeviceType(device);
        var friendlyName = string.IsNullOrWhiteSpace(device.FriendlyName) ? sourceTopic : device.FriendlyName.Trim();

        string? firmwareVersion = null;
        if (device is DiscoveredCoordinatorDevice coord) firmwareVersion = coord.FirmwareVersion?.StateKey;

        var droppedOptionMetadata = new List<string>();
        var descriptor = DiscoveredDeviceDescriptors.Build(device, droppedOptionMetadata);
        if (await RejectOrAcceptReportAsync(device.SourceId, descriptor, cancellationToken).ConfigureAwait(false)) return null;

        var request = new PluginDeviceRuntimeDiscoveryRequest(instanceId, device.SourceId, sourceTopic, deviceType, friendlyName, firmwareVersion)
        {
            FriendlyNameIsFallback = string.IsNullOrWhiteSpace(device.FriendlyName),
            DescriptorFollows = descriptor is not null,
        };
        var announcement = origin == ModelChangeOrigin.Discovery && CollapseRequestOf(device, replacedSourceIds) is null
            ? await _announcements.OpenAsync(request, descriptor, cancellationToken).ConfigureAwait(false)
            : default;
        if (announcement.AlreadyChecked is { } known)
        {
            CacheLogicalSource(device.SourceId, known, sourceTopic);
            return null;
        }

        foreach (var drop in droppedOptionMetadata)
        {
            logger.LogWarning("Plugin instance {InstanceId}: option metadata dropped for {SourceId}: {Reason}",
                instanceId, device.SourceId, drop);
        }

        var capabilities = DeviceCapabilityRows.FromDescriptor(descriptor).ToList();
        var registration = await runtimeService.SyncDiscoveredDeviceAsync(
            request,
            capabilities.Select(c => new ContractDeviceCapabilityDto(c.Key, c.DisplayName, c.IsControllable)).ToList(),
            ContractSourceHealth.Online,
            DeferLogicalDevicePush,
            cancellationToken);

        if (registration == null)
        {
            return null;
        }

        CacheLogicalSource(device.SourceId, registration, sourceTopic);
        var discovery = new Discovery(scope.ServiceProvider, dbContext, runtimeService, realtimeNotifier, device, origin,
            redescribeJobId, replacedSourceIds, descriptor, capabilities, sourceTopic, now);
        if (registration.ActiveSourceSwitched)
        {
            discovery.SwitchedDeviceIds.Add(registration.LogicalDeviceId);
        }

        GatedRegistration? persisted;
        try
        {
            persisted = await PersistDiscoveryAsync(discovery, registration, cancellationToken);
        }
        finally
        {
            QueueSwitches(discovery.SwitchedDeviceIds);
        }

        if (persisted is not { } gated)
        {
            return null;
        }

        if (await CorrelateOnboardingAsync(scope.ServiceProvider, device.SourceId, gated.Registration.LogicalDeviceId, cancellationToken))
        {
            announcement.Checked(gated.Registration);
        }

        return redescribeJobId is null ? null : gated.Applied;
    }

    private async Task<GatedRegistration?> PersistDiscoveryAsync(
        Discovery discovery, PluginDeviceRuntimeResolution registration, CancellationToken cancellationToken)
    {
        var dbContext = discovery.DbContext;
        var sourceId = discovery.Device.SourceId;
        var deviceLock = GetDeviceLock(sourceId);
        await deviceLock.WaitAsync(cancellationToken);
        try
        {
            var gated = await ApplyDiscoveryGateAsync(discovery, registration, cancellationToken);
            var effectiveRegistration = gated.Registration;

            var logicalDevice = await dbContext.LogicalDevices.SingleAsync(d => d.Id == effectiveRegistration.LogicalDeviceId, cancellationToken);

            if (!await dbContext.PluginInstances.AnyAsync(instance => instance.Id == instanceId, cancellationToken))
            {
                logger.LogWarning(
                    "Plugin instance {InstanceId}: skipping capability descriptor persist for logical device {LogicalDeviceId} because the plugin instance no longer exists.",
                    instanceId,
                    logicalDevice.Id);
                return null;
            }

            await DeviceCapabilityRows.SyncAsync(dbContext, logicalDevice.Id, effectiveRegistration.DeviceSourceId, discovery.Capabilities, cancellationToken);

            if (gated.Applied is { } applied)
            {
                await PublishCapabilityDescriptorAsync(dbContext, discovery.Services.GetRequiredService<ILiveDeviceStates>(), discovery.RealtimeNotifier, effectiveRegistration, applied.Descriptor, discovery.Now, cancellationToken);
            }

            return gated;
        }
        finally
        {
            deviceLock.Release();
        }
    }

    private async Task<GatedRegistration> ApplyDiscoveryGateAsync(
        Discovery discovery, PluginDeviceRuntimeResolution registration, CancellationToken cancellationToken)
    {
        var device = discovery.Device;
        var collapse = CollapseRequestOf(device, discovery.ReplacedSourceIds);
        if (discovery.Descriptor is not { } descriptor)
        {
            if (collapse is not null && _collapseWithoutDescriptorWarned.TryAdd(device.SourceId, 0))
            {
                logger.LogWarning("Plugin instance {InstanceId}: {SourceId} ({DeviceType}) names replaced sources but has no capability descriptor, so no collapse runs.",
                    instanceId, device.SourceId, device.GetType().Name);
            }
            return new GatedRegistration(registration, Applied: null);
        }

        var gate = discovery.Services.GetRequiredService<IDeviceModelGate>();
        var applied = collapse is not null
            ? await gate.ApplyCollapsingAsync(registration.DeviceSourceId, discovery.Origin, descriptor, collapse, discovery.RedescribeJobId, cancellationToken).ConfigureAwait(false)
            : discovery.RedescribeJobId is { } jobId
            ? await gate.ApplyRedescribeAsync(registration.DeviceSourceId, descriptor, jobId, cancellationToken).ConfigureAwait(false)
            : await gate.ApplyAsync(registration.DeviceSourceId, discovery.Origin, descriptor, cancellationToken).ConfigureAwait(false);
        QueueDefinition(discovery.Services, applied.Rehome?.TargetDeviceId ?? registration.LogicalDeviceId, applied);
        if (applied.Collapse is { } collapsed)
        {
            discovery.Services.GetRequiredService<TelemetryLastValues>().Forget(collapsed.RemovedSources.Select(removed => removed.SourceId));
            discovery.SwitchedDeviceIds.UnionWith(collapsed.OldDeviceIds);
            await AfterCollapseAsync(discovery.RuntimeService, collapsed, cancellationToken).ConfigureAwait(false);
        }
        if (applied.CollapseDeferred is { } deferred && logger.IsEnabled(LogLevel.Information))
        {
            var replacedSources = string.Join(", ", deferred.ReplacedSourceIds);
            LogCollapseDeferred(logger, instanceId, device.SourceId, deferred.ReportingDeviceId, replacedSources);
        }
        if (applied.Rehome is not { } rehome)
        {
            return new GatedRegistration(registration, applied);
        }

        var rehomed = registration with { LogicalDeviceId = rehome.TargetDeviceId };
        CacheLogicalSource(device.SourceId, rehomed, discovery.SourceTopic);
        discovery.SwitchedDeviceIds.UnionWith([rehome.OldDeviceId, rehome.TargetDeviceId]);
        await discovery.RuntimeService.NotifyRehomedAsync(rehome.OldDeviceId, rehome.TargetDeviceId, rehome.OldPreviousAvailability, rehome.TargetPreviousAvailability, DeferLogicalDevicePush, cancellationToken);
        return new GatedRegistration(rehomed, applied);
    }

    private async Task<bool> CorrelateOnboardingAsync(IServiceProvider services, string sourceId, Guid deviceId, CancellationToken cancellationToken)
    {
        try
        {
            var correlation = services.GetRequiredService<IOnboardingCorrelationService>();
            await correlation.CorrelateDeviceAsync(
                instanceId, sourceId, deviceId.ToString(), cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Plugin instance {InstanceId}: onboarding correlation for device {SourceId} failed; device discovery is unaffected.",
                instanceId, sourceId);
            return false;
        }
    }

    private sealed record Discovery(
        IServiceProvider Services,
        ReeveDbContext DbContext,
        IPluginDeviceRuntimeService RuntimeService,
        IDeviceRealtimeNotifier RealtimeNotifier,
        TypedDiscoveredDevice Device,
        ModelChangeOrigin Origin,
        Guid? RedescribeJobId,
        IReadOnlyList<string>? ReplacedSourceIds,
        CapabilityAvailabilityDescriptor? Descriptor,
        List<DeviceCapabilityDefinition> Capabilities,
        string SourceTopic,
        DateTimeOffset Now)
    {
        public HashSet<Guid> SwitchedDeviceIds { get; } = [];
    }

    private sealed record GatedRegistration(PluginDeviceRuntimeResolution Registration, DeviceModelGateResult? Applied);

    private async Task AfterCollapseAsync(IPluginDeviceRuntimeService runtimeService,
        DeviceModelCollapseResult collapsed, CancellationToken cancellationToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            var sources = string.Join(", ", collapsed.RemovedSources.Select(removed => removed.ExternalId));
            var oldDevices = string.Join(", ", collapsed.OldDeviceIds);
            var retired = string.Join(", ", collapsed.RetiredDeviceIds);
            var map = string.Join("; ", collapsed.Mapped.SelectMany(device => device.Mappings.Select(mapping =>
                    $"{device.OldDeviceId}:{mapping.OldChannelNumber?.ToString() ?? "whole"}->{mapping.NewChannelNumber}")));
            var eventId = collapsed.EventId?.ToString() ?? "(null)";
            LogCollapseApplied(logger, instanceId, collapsed.NewDeviceId, eventId, sources, oldDevices, retired, map);
        }
        foreach (var message in collapsed.Ignored)
            logger.LogWarning("Plugin instance {InstanceId}: collapse into {DeviceId} could not carry a mapping: {Reason}", instanceId, collapsed.NewDeviceId, message);
        foreach (var removed in collapsed.RemovedSources)
        {
            _sources.ForgetLogicalSource(removed.ExternalId);
            _health.ForgetHealth(removed.ExternalId);
            _health.ForgetOffline(removed.ExternalId.Trim());
            await reportRejections.ClearAsync(removed.ExternalId, cancellationToken).ConfigureAwait(false);
        }
        foreach (var oldDeviceId in collapsed.OldDeviceIds)
        {
            try { await runtimeService.NotifyRehomedAsync(oldDeviceId, collapsed.NewDeviceId, deferPush: DeferLogicalDevicePush, cancellationToken: cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Plugin instance {InstanceId}: viewers of device {DeviceId} were not told about the collapse; they catch up on their next refresh.", instanceId, oldDeviceId);
            }
        }
    }

    public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken) =>
        DeviceStateChangedAsync(deviceSourceId, stateJson, sourceObservedAtUtc: null, cancellationToken);

    public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, DateTimeOffset? sourceObservedAtUtc, CancellationToken cancellationToken)
    {
        if (RefusedAfterDispose(nameof(DeviceStateChangedAsync))) return Task.CompletedTask;
        LogPluginInstanceBufferingStateChange(logger, instanceId, deviceSourceId);

        var now = systemClock.UtcNow;
        _ingestQueue.Enqueue(new DeviceStateUpdate(deviceSourceId, stateJson, now, SourceObservedAtUtc: sourceObservedAtUtc));

        return Task.CompletedTask;
    }

    public Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (RefusedAfterDispose(nameof(DeviceStateChangedAsync))) return Task.CompletedTask;
        LogPluginInstanceBufferingCanonicalState(logger, instanceId, deviceSourceId);

        var now = systemClock.UtcNow;
        _ingestQueue.Enqueue(new DeviceStateUpdate(deviceSourceId, rawVendorPayload ?? string.Empty, now, state, state.LastUpdateUtc));

        return Task.CompletedTask;
    }

    public async Task DeviceCapabilitiesChangedAsync(string deviceSourceId, CapabilityAvailabilityDescriptor descriptor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (RefusedAfterDispose(nameof(DeviceCapabilitiesChangedAsync))) return;
        if (await RejectOrAcceptReportAsync(deviceSourceId, descriptor, cancellationToken).ConfigureAwait(false)) return;
        LogPluginInstanceCapabilityDescriptorDeclared(
            logger,
            instanceId,
            deviceSourceId,
            descriptor.DeviceType,
            descriptor.Capabilities.Count);

        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var runtimeService = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();
        var realtimeNotifier = scope.ServiceProvider.GetRequiredService<IDeviceRealtimeNotifier>();

        var now = systemClock.UtcNow;
        var switchedDeviceIds = new HashSet<Guid>();
        var deviceLock = GetDeviceLock(deviceSourceId);
        await deviceLock.WaitAsync(cancellationToken);
        try
        {
            var logicalResolution = await _sources.ResolveOwnedSourceAsync(runtimeService, deviceSourceId, cancellationToken);
            if (logicalResolution == null)
            {
                logger.LogWarning("Plugin instance {InstanceId}: capability descriptor for unknown source {SourceId} ignored.", instanceId, deviceSourceId);
                return;
            }

            DeviceModelGateResult applied;
            try
            {
                applied = await scope.ServiceProvider.GetRequiredService<IDeviceModelGate>()
                    .ApplyAsync(logicalResolution.DeviceSourceId, ModelChangeOrigin.CapabilitiesChanged, descriptor, cancellationToken);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("no longer exists", StringComparison.Ordinal)
                && !DatabaseContention.IsDatabaseFault(ex))
            {
                logger.LogWarning("Plugin instance {InstanceId}: capability descriptor for removed source {SourceId} ignored.", instanceId, deviceSourceId);
                return;
            }
            var effectiveResolution = logicalResolution;
            QueueDefinition(scope.ServiceProvider, applied.Rehome?.TargetDeviceId ?? logicalResolution.LogicalDeviceId, applied);
            if (applied.Rehome is { } rehome)
            {
                effectiveResolution = logicalResolution with { LogicalDeviceId = rehome.TargetDeviceId };
                _sources.CacheRehomedSource(effectiveResolution);
                switchedDeviceIds.UnionWith([rehome.OldDeviceId, rehome.TargetDeviceId]);
                await runtimeService.NotifyRehomedAsync(rehome.OldDeviceId, rehome.TargetDeviceId, rehome.OldPreviousAvailability, rehome.TargetPreviousAvailability, DeferLogicalDevicePush, cancellationToken);
            }
            await PublishCapabilityDescriptorAsync(dbContext, scope.ServiceProvider.GetRequiredService<ILiveDeviceStates>(), realtimeNotifier, effectiveResolution, applied.Descriptor, now, cancellationToken);
        }
        finally
        {
            deviceLock.Release();
            QueueSwitches(switchedDeviceIds);
        }
    }

    private void QueueDefinition(IServiceProvider services, Guid logicalDeviceId, DeviceModelGateResult applied)
    {
        if (!applied.DefinitionChanged) return;
        var definitions = services.GetRequiredService<IDeviceDefinitionAnnouncer>();
        DeferLogicalDevicePush(cancellationToken => definitions.AnnounceAsync([logicalDeviceId], cancellationToken));
    }

    private async Task PublishCapabilityDescriptorAsync(
        ReeveDbContext dbContext,
        ILiveDeviceStates liveStates,
        IDeviceRealtimeNotifier realtimeNotifier,
        PluginDeviceRuntimeResolution resolution,
        CapabilityAvailabilityDescriptor descriptor,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var logicalDevice = await dbContext.LogicalDevices
            .AsNoTracking()
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .SingleOrDefaultAsync(d => d.Id == resolution.LogicalDeviceId, cancellationToken);
        if (logicalDevice == null) return;
        await liveStates.ShowLiveAsync(logicalDevice, cancellationToken);

        var reportingSource = logicalDevice.Sources.FirstOrDefault(s => s.Id == resolution.DeviceSourceId);
        var held = reportingSource?.CurrentState;
        var reportedState = held?.RawPayloadJson?.RootElement.Clone();
        var canonicalState = reportingSource is null ? null : CanonicalDeviceStateReader.Read(reportingSource);
        var canonicalStateMap = canonicalState is null ? null : CanonicalDeviceStateMap.Build(canonicalState, descriptor);
        var stateBytes = reportedState?.GetRawText().Length ?? 0;
        var ttl = DeviceFreshnessLabel.ResolveTtl(logicalDevice.DeviceType, freshness, logicalDevice.FreshnessTtlSecondsOverride);

        if (logicalDevice.ActiveSourceId != resolution.DeviceSourceId)
        {
            if (reportingSource is null || held is null) return;
            _realtimePushes.Enqueue(PushSourceStateChanged(realtimeNotifier,
                new DeviceSourceStateChangedEvent(
                    logicalDevice.Id,
                    reportingSource.Id,
                    reportedState,
                    held.CapturedAtUtc,
                    held.LastSeenAtUtc,
                    ComputeFreshness(ActiveSourceSelection.AvailabilityOf(reportingSource.Health), now, held.LastSeenAtUtc, ttl),
                    canonicalStateMap)),
                RealtimeStatePushBytes(stateBytes, canonicalStateMap, null));
            return;
        }

        var lastSeen = held?.LastSeenAtUtc ?? now;
        _realtimePushes.Enqueue(PushStateChanged(realtimeNotifier,
            new DeviceStateChangedEvent(
                logicalDevice.Id,
                reportedState,
                now,
                lastSeen,
                ComputeFreshness(logicalDevice.Availability, now, held?.LastSeenAtUtc, ttl),
                logicalDevice.DeviceType,
                CanonicalState: canonicalStateMap)
            {
                DeviceSourceId = resolution.DeviceSourceId,
                Silent = DeviceFreshnessLabel.IsSilent(logicalDevice.DeviceType, lastSeen, now, freshness),
                SourceCanonicalState = canonicalStateMap,
                SourceState = reportedState,
            }),
            RealtimeStatePushBytes(2 * stateBytes, canonicalStateMap, canonicalStateMap));
    }

    private async Task<bool> RejectOrAcceptReportAsync(string sourceId, CapabilityAvailabilityDescriptor? descriptor, CancellationToken cancellationToken)
    {
        var deviceLock = GetDeviceLock(sourceId);
        await deviceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (descriptor is not null && ChannelDeclarationRules.HasInvalidDeclaration(descriptor, out var capabilityKey, out var reason))
            {
                _channelWarnings.LogInvalidChannelDeclaration(sourceId, descriptor, capabilityKey, reason);
                await reportRejections.RejectedAsync(sourceId, capabilityKey, reason, cancellationToken).ConfigureAwait(false);
                return true;
            }

            await reportRejections.ClearAsync(sourceId, cancellationToken).ConfigureAwait(false);
            return false;
        }
        finally
        {
            deviceLock.Release();
        }
    }

    public async Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken)
    {
        if (RefusedAfterDispose(nameof(DeviceRemovedAsync))) return;
        LogPluginInstanceDeviceRemoved(logger, instanceId, deviceSourceId);

        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var runtimeService = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();

        var deviceLock = GetDeviceLock(deviceSourceId);
        await deviceLock.WaitAsync(cancellationToken);
        try
        {
            await reportRejections.ClearAsync(deviceSourceId, cancellationToken).ConfigureAwait(false);
            await StopMotionRepeaterAsync(deviceSourceId);
            var resolution = await _sources.ResolveLogicalSourceAsync(runtimeService, deviceSourceId, cancellationToken);
            if (resolution == null) return;

            var currentOwner = await dbContext.DeviceSources.AsNoTracking()
                .Where(item => item.Id == resolution.DeviceSourceId)
                .Select(item => EF.Property<Guid?>(item, "LogicalDeviceId"))
                .FirstOrDefaultAsync(cancellationToken);
            if (currentOwner is not { } ownerNow || !await dbContext.LogicalDevices.AnyAsync(d => d.Id == ownerNow, cancellationToken))
            {
                _sources.ForgetLogicalSource(deviceSourceId);
                return;
            }

            var removal = new SourceRemoval();
            await LogicalDeviceRemoval.RunAtomicallyAsync(dbContext,
                () => RemoveSourceAsync(scope.ServiceProvider, dbContext, resolution, deviceSourceId, removal, cancellationToken),
                cancellationToken);
            if (removal.ModelRemovalRecorded) scope.ServiceProvider.GetRequiredService<IDeviceModelJobSignal>().Pulse();
            if (removal is { ActiveSourceSwitched: true, LogicalDevice: { } remaining }) QueueSwitches([remaining.Id]);

            await FinishSourceRemovalAsync(scope.ServiceProvider, dbContext, deviceSourceId, removal, cancellationToken);
        }
        finally
        {
            deviceLock.Release();
        }
    }

    private async Task RemoveSourceAsync(IServiceProvider services, ReeveDbContext dbContext,
        PluginDeviceRuntimeResolution resolution, string deviceSourceId, SourceRemoval removal, CancellationToken cancellationToken)
    {
        var gate = services.GetRequiredService<IDeviceModelGate>();
        await gate.LockForModelChangeAsync([resolution.DeviceSourceId], [], cancellationToken);
        var ownerId = await dbContext.DeviceSources.AsNoTracking()
            .Where(item => item.Id == resolution.DeviceSourceId)
            .Select(item => EF.Property<Guid>(item, "LogicalDeviceId"))
            .FirstOrDefaultAsync(cancellationToken);
        if (ownerId == Guid.Empty) return;
        dbContext.ChangeTracker.Clear();
        await dbContext.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {ownerId} FOR UPDATE", cancellationToken);
        var logicalDevice = await dbContext.LogicalDevices
            .Include(d => d.Sources)
            .ThenInclude(item => item.CurrentState)
            .SingleOrDefaultAsync(d => d.Id == ownerId, cancellationToken);
        removal.LogicalDevice = logicalDevice;
        var source = logicalDevice?.Sources.FirstOrDefault(s => s.PluginInstanceId == instanceId && s.ExternalId == deviceSourceId);
        removal.Source = source;
        if (logicalDevice is null || source is null) return;

        removal.TelemetryCacheSourceIds = logicalDevice.Sources.Count == 1
            ? logicalDevice.Sources.Select(s => s.Id).ToList()
            : [source.Id];

        if (logicalDevice.Sources.Count == 1)
        {
            removal.KeptForMeters = await LogicalDeviceRemoval.MetersReadingFromAsync(dbContext,
                dbContext.LogicalDevices.Where(item => item.Id == ownerId).Select(item => item.Id), cancellationToken);
            if (removal.KeptForMeters.Count > 0) return;
            await DeleteLastSourceDeviceAsync(dbContext, logicalDevice, cancellationToken);
            removal.DeviceDeleted = true;
        }
        else
        {
            await gate.RecordSourceRemovedInTransactionAsync(logicalDevice.Id, source.Id, cancellationToken);
            removal.ModelRemovalRecorded = true;
            var previousActiveSourceId = logicalDevice.ActiveSourceId;
            dbContext.DeviceSources.Remove(logicalDevice.DetachSource(source.Id, DateTimeOffset.UtcNow));
            removal.ActiveSourceSwitched = ActiveSourceSelection.Switched(previousActiveSourceId, logicalDevice.ActiveSourceId);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static async Task DeleteLastSourceDeviceAsync(ReeveDbContext dbContext, LogicalDevice logicalDevice, CancellationToken cancellationToken)
    {
        var sourceIds = logicalDevice.Sources.Select(s => s.Id).ToList();
        dbContext.DeviceCurrentStates.RemoveRange(await dbContext.DeviceCurrentStates.Where(s => sourceIds.Contains(s.DeviceSourceId)).ToListAsync(cancellationToken));
        dbContext.DeviceCapabilities.RemoveRange(await dbContext.DeviceCapabilities.Where(c => c.LogicalDeviceId == logicalDevice.Id).ToListAsync(cancellationToken));
        await dbContext.DeviceCommandLogs.Where(c => c.LogicalDeviceId == logicalDevice.Id).ExecuteDeleteAsync(cancellationToken);
        dbContext.DeviceCloudExposures.RemoveRange(await dbContext.DeviceCloudExposures.Where(m => m.LogicalDeviceId == logicalDevice.Id).ToListAsync(cancellationToken));
        dbContext.DeviceAccessOverrides.RemoveRange(await dbContext.DeviceAccessOverrides.Where(o => o.LogicalDeviceId == logicalDevice.Id).ToListAsync(cancellationToken));

        await LogicalDeviceRemoval.RemoveAsync(dbContext, logicalDevice, cancellationToken);
    }

    private async Task FinishSourceRemovalAsync(IServiceProvider services, ReeveDbContext dbContext, string deviceSourceId,
        SourceRemoval removal, CancellationToken cancellationToken)
    {
        if (removal.LogicalDevice is not { } logicalDevice)
        {
            _sources.ForgetLogicalSource(deviceSourceId);
            return;
        }

        if (removal.Source is null)
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: refusing to remove source {SourceId} for logical device {LogicalDeviceId} because it's not owned by this plugin instance or not found.",
                instanceId,
                deviceSourceId,
                logicalDevice.Id);
            return;
        }

        if (removal.KeptForMeters.Count > 0)
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: source {SourceId} was reported removed, but utility meters read from logical device {LogicalDeviceId}; the device is kept and marked offline.",
                instanceId, deviceSourceId, logicalDevice.Id);
            await RecordAvailabilityLockedAsync(services, deviceSourceId, online: false, cancellationToken);
            await services.GetRequiredService<IDeviceKeptForMetersAlerts>()
                .KeptAsync(logicalDevice.Id, logicalDevice.FriendlyName, removal.KeptForMeters, cancellationToken);
            return;
        }

        if (removal.DeviceDeleted)
        {
            await AutomationModelBlock.ReleaseUnblockedAsync(dbContext, cancellationToken);

            await services.GetRequiredService<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>()
                .SyncDevicesAsync([logicalDevice.Id], cancellationToken);
        }

        _health.ForgetOffline(_sources.CanonicalSourceKey(deviceSourceId));
        _sources.ForgetLogicalSource(deviceSourceId);
        _health.ForgetHealth(deviceSourceId);

        services.GetRequiredService<TelemetryLastValues>().Forget(removal.TelemetryCacheSourceIds);
    }

    private sealed class SourceRemoval
    {
        public LogicalDevice? LogicalDevice { get; set; }

        public DeviceSource? Source { get; set; }

        public List<Guid> TelemetryCacheSourceIds { get; set; } = [];

        public IReadOnlyList<string> KeptForMeters { get; set; } = [];

        public bool DeviceDeleted { get; set; }

        public bool ModelRemovalRecorded { get; set; }

        public bool ActiveSourceSwitched { get; set; }
    }

    private void QueueSwitches(IReadOnlyCollection<Guid> logicalDeviceIds) =>
        QueueSwitches(logicalDeviceIds.ToDictionary(id => id, _ => false));

    private void QueueSwitches(Dictionary<Guid, bool> statePublishedByDevice)
    {
        foreach (var (logicalDeviceId, statePublished) in statePublishedByDevice)
        {
            _switches.Add(logicalDeviceId, statePublished);
        }

        _ingestQueue.EnqueueFeedPublishes([.. statePublishedByDevice.Keys.Select(AnnounceSwitch)]);
    }

    private QueuedFeedPublish AnnounceSwitch(Guid logicalDeviceId) =>
        new(new FeedKey(true, $"switch:{logicalDeviceId:N}"),
            cancellationToken => _switches.AnnounceAsync(logicalDeviceId, cancellationToken),
            deviceIngest.QueueItemOverheadBytes, 0);

    private static QueuedFeedPublish PublishState(InfrastructureDeviceStateFeed feed, DeviceStateSnapshot snapshot, Automations.Triggers.DeviceStateWrite? write, int overhead) =>
        new(new FeedKey(false, snapshot.SourceId), ct => feed.PublishAsync(snapshot, write, ct), Encoding.UTF8.GetByteCount(snapshot.StateJson ?? string.Empty) + overhead, 0);

    private static QueuedFeedPublish PublishTypedState(
        InfrastructureTypedDeviceStateFeed feed,
        TypedDeviceSnapshot snapshot,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
        InfrastructureTypedDeviceStateFeed.CanonicalStateStamp stamp,
        int overhead) =>
        new(new FeedKey(true, snapshot.SourceId), ct => feed.PublishAsync(snapshot, canonicalState, stamp, ct), snapshot.SourceId.Length * 2 + canonicalState.Count * 128 + 256 + overhead, 0);

    private static Func<CancellationToken, Task> PushStateChanged(IDeviceRealtimeNotifier notifier, DeviceStateChangedEvent stateChanged) =>
        ct => notifier.NotifyDeviceStateChangedAsync(stateChanged, ct);

    private static Func<CancellationToken, Task> PushSourceStateChanged(IDeviceRealtimeNotifier notifier, DeviceSourceStateChangedEvent sourceChanged) =>
        ct => notifier.NotifyDeviceSourceStateChangedAsync(sourceChanged, ct);

    private void DeferLogicalDevicePush(Func<CancellationToken, Task> push) =>
        _realtimePushes.Enqueue(push, RealtimeLogicalDevicePushBytes + deviceIngest.QueueItemOverheadBytes);

    private long RealtimeStatePushBytes(
        long stateBytes,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? canonicalState,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? sourceCanonicalState) =>
        stateBytes
        + ((canonicalState?.Count ?? 0) + (sourceCanonicalState?.Count ?? 0)) * (long)RealtimeCanonicalValueBytes
        + deviceIngest.QueueItemOverheadBytes;

    private readonly record struct QueuedRealtimePush(Func<CancellationToken, Task> Push, long Bytes);

    private async Task ProcessBatchAsync(IReadOnlyCollection<DeviceStateUpdate> updates, StateBatchOutcome outcome, CancellationToken cancellationToken)
    {
        var feedPublishes = new List<QueuedFeedPublish>();
        var switchedDevices = new Dictionary<Guid, bool>();
        try
        {
            await StoreBatchAsync(updates, feedPublishes, switchedDevices, outcome, cancellationToken);
        }
        finally
        {
            _ingestQueue.EnqueueFeedPublishes(feedPublishes);
            QueueSwitches(switchedDevices);
        }
    }

    private async Task StoreBatchAsync(
        IReadOnlyCollection<DeviceStateUpdate> updates, List<QueuedFeedPublish> feedPublishes, Dictionary<Guid, bool> switchedDevices,
        StateBatchOutcome outcome, CancellationToken cancellationToken)
    {
        if (updates.Count == 0) return;

        if (BeforeProcessBatchAsync is { } beforeProcessBatch)
            await beforeProcessBatch(cancellationToken);
        foreach (var update in updates)
            ProcessedStateUpdateObserver?.Invoke(update.DeviceSourceId, update.StateJson, update.StateOnly);

        LogProcessingStateBatch(logger, instanceId, updates.Count);

        using var scope = serviceScopeFactory.CreateScope();
        var runtimeService = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();
        var realtimeNotifier = scope.ServiceProvider.GetRequiredService<IDeviceRealtimeNotifier>();

        var notifications = new List<QueuedRealtimePush>();
        var readings = new List<TelemetryReading>();
        var history = new List<HistoryRow>();
        var deviceViews = new DeviceIngestBatch(_ingestViewCache);

        var lastValues = scope.ServiceProvider.GetRequiredService<TelemetryLastValues>();
        var batch = new StateBatch(runtimeService, realtimeNotifier, deviceViews, notifications, feedPublishes, switchedDevices, readings, history, lastValues);

        await StoreCurrentStatesAsync(batch, scope.ServiceProvider.GetRequiredService<ILiveDeviceStates>(), updates, outcome, cancellationToken);

        var deltaUsageSeries = readings.Count == 0
            ? FrozenSet<(Guid, string)>.Empty
            : scope.ServiceProvider.GetRequiredService<Utility.DeltaUsageMeterIndex>().Series;
        var plan = TelemetryAppendPlanner.Plan(readings, lastValues, deltaUsageSeries, telemetryIngest.SourceTimeWindow);
        foreach (var row in plan.Rows)
        {
            _telemetry.WarnIfTextShortened(row.Reading);
            history.Add(new HistoryRow.Reading(row.Reading.Series, row.Sample));
        }

        scope.ServiceProvider.GetRequiredService<HistoryWriter>().Offer(history, plan.Advances);
        outcome.HistoryHandedOver = true;
        if (AfterHistoryHandedOverAsync is { } afterHandOver)
            await afterHandOver(cancellationToken);

        foreach (var notification in notifications) _realtimePushes.Enqueue(notification.Push, notification.Bytes);
    }

    private async Task ApplyCameraMotionStateAsync(
        DeviceStateUpdate update, DeviceIngestView device, PluginDeviceRuntimeResolution resolution, CancellationToken cancellationToken)
    {
        if (update.CanonicalState is Reeve.Contracts.Devices.Canonical.CameraDevice { Motion: true } && MotionGateDecision.IsCameraType(device.DeviceType))
        {
            await _motionRepeaters.StartOrKeepAsync(
                resolution.ExternalId.Trim(), resolution.LogicalDeviceId, resolution.DeviceSourceId, device.DeviceType,
                update.SourceObservedAtUtc, cancellationToken);
            return;
        }

        await StopMotionRepeaterAsync(update.DeviceSourceId);
    }

    private async Task<bool> HeldMotionAsync(Guid logicalDeviceId, Guid deviceSourceId, CancellationToken cancellationToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var readings = await scope.ServiceProvider.GetRequiredService<ILiveDeviceStates>()
            .ReadAsync([new AskedDevice(logicalDeviceId, [deviceSourceId])], cancellationToken);
        var held = readings[logicalDeviceId].Sources.FirstOrDefault(state => state.SourceId == deviceSourceId);
        return CameraStoredState.Read(held?.TypedStateJson).Moving;
    }

    private async Task SignalPtzWindowAsync(Guid cameraId, DateTimeOffset movedAt, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = serviceScopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ICameraPtzQuietWindow>().SignalAsync(cameraId, movedAt, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Plugin instance {InstanceId}: the PTZ quiet window of camera {CameraId} could not be signalled; motion it causes may count.", instanceId, cameraId);
        }
    }

    private async Task StoreCurrentStatesAsync(
        StateBatch batch, ILiveDeviceStates liveStates, IReadOnlyCollection<DeviceStateUpdate> updates, StateBatchOutcome outcome,
        CancellationToken cancellationToken)
    {
        var held = new List<SemaphoreSlim>();
        try
        {
            await TakeSourceLocksAsync(updates, held, cancellationToken);
            var prepared = await PrepareUpdatesAsync(batch, updates, cancellationToken);
            var answers = await PreparedStateReports.SendAsync(liveStates, prepared, outcome, cancellationToken);
            for (var index = 0; index < prepared.Count; index++)
            {
                await CollectAnswerAsync(batch, prepared[index], answers[index], cancellationToken);
            }
        }
        finally
        {
            held.ForEach(sourceLock => sourceLock.Release());
        }
    }

    private async Task TakeSourceLocksAsync(
        IReadOnlyCollection<DeviceStateUpdate> updates, List<SemaphoreSlim> held, CancellationToken cancellationToken)
    {
        foreach (var sourceLock in updates.Select(update => GetDeviceLock(update.DeviceSourceId)).Distinct().ToList())
        {
            await sourceLock.WaitAsync(cancellationToken);
            held.Add(sourceLock);
        }
    }

    private async Task<List<PreparedStateUpdate>> PrepareUpdatesAsync(
        StateBatch batch, IReadOnlyCollection<DeviceStateUpdate> updates, CancellationToken cancellationToken)
    {
        var prepared = new List<PreparedStateUpdate>(updates.Count);
        foreach (var update in updates.GroupBy(u => u.DeviceSourceId).SelectMany(group => group))
        {
            if (await PrepareUpdateAsync(batch, update, cancellationToken) is { } ready)
            {
                prepared.Add(ready);
            }
        }

        return prepared;
    }

    private async Task<PreparedStateUpdate?> PrepareUpdateAsync(StateBatch batch, DeviceStateUpdate update, CancellationToken cancellationToken)
    {
        var deviceSourceId = update.DeviceSourceId;
        var now = update.CapturedAtUtc;

        var logicalResolution = await _sources.ResolveOwnedSourceAsync(batch.RuntimeService, deviceSourceId, cancellationToken);
        if (logicalResolution == null)
        {
            return null;
        }

        var predatesOffline = _health.PredatesOfflineReport(deviceSourceId, now);
        var healthResult = predatesOffline
            ? (PersistedHealthDiffers: false, ActiveSourceSwitched: false)
            : await _health.RecordSourceHealthIfChangedAsync(
                batch.RuntimeService, deviceSourceId, logicalResolution, ContractSourceHealth.Online, now,
                DeferLogicalDevicePush, cancellationToken);
        if (healthResult.PersistedHealthDiffers)
        {
            batch.DeviceViews.Evict(logicalResolution.LogicalDeviceId);
        }
        if (healthResult.ActiveSourceSwitched)
        {
            batch.StatePublishedBySwitchedDevice[logicalResolution.LogicalDeviceId] = false;
        }

        var device = await batch.DeviceViews.GetAsync(logicalResolution.LogicalDeviceId, cancellationToken);
        if (device is null)
        {
            _sources.InvalidateLogicalSourceOwner(deviceSourceId);
            await StopMotionRepeaterAsync(deviceSourceId);
            return null;
        }

        if (ReadStorableState(update) is not { } storable)
        {
            return null;
        }

        return new PreparedStateUpdate(
            IngestedState.Of(update, logicalResolution, device, storable),
            predatesOffline,
            TelemetrySampleIdentity.StateOrderingInstant(update.CanonicalState?.LastUpdateUtc, now, telemetryIngest.SourceTimeWindow));
    }

    private async Task CollectAnswerAsync(
        StateBatch batch, PreparedStateUpdate prepared, DeviceReportAnswer? answer, CancellationToken cancellationToken)
    {
        var state = prepared.State;
        switch (answer)
        {
            case DeviceReportAnswer.NotMySource:
                await ForgetDepartedSourceAsync(batch, state);
                break;
            case DeviceReportAnswer.OlderThanHeld:
                LogStaleReorderRejected(logger, instanceId, state.Update.DeviceSourceId, prepared.OrderingInstant);
                CollectTelemetry(batch.Readings, state);
                break;
            case DeviceReportAnswer.Accepted accepted:
                batch.LastValues.Observe(state.Resolution.DeviceSourceId, accepted.StateVersion);
                await ApplyFreshStateAsync(batch.History, state, accepted, prepared.PredatesOffline, cancellationToken);
                CollectTelemetry(batch.Readings, state);
                QueueStatePublishes(batch, state, accepted);
                break;
        }
    }

    private async Task ForgetDepartedSourceAsync(StateBatch batch, IngestedState state)
    {
        var deviceSourceId = state.Update.DeviceSourceId;
        batch.DeviceViews.Evict(state.Resolution.LogicalDeviceId);
        _sources.InvalidateLogicalSourceOwner(deviceSourceId);
        await StopMotionRepeaterAsync(deviceSourceId);
        LogSourceLeftLogicalDevice(logger, instanceId, deviceSourceId, state.Resolution.LogicalDeviceId);
    }

    private StorableState? ReadStorableState(DeviceStateUpdate update)
    {
        var rawRead = DeviceStateText.ReadRawState(update.StateJson, update.CanonicalState is not null, out var rawForDb, out var stateElement);
        if (rawRead == DeviceStateText.RawStateRead.Refused)
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: device {DeviceSourceId} reported an unparseable or too-deeply-nested (> {MaxDepth}) state payload; skipping this update.",
                instanceId, update.DeviceSourceId, DeviceStateText.MaxDeviceStateJsonDepth);
            return null;
        }
        if (rawRead == DeviceStateText.RawStateRead.VendorPayloadDiscarded)
        {
            LogVendorPayloadDiscarded(logger, instanceId, update.DeviceSourceId);
        }

        if (!DeviceStateText.TryPrepareStateText(rawForDb, update.CanonicalState, out var typedStateJson, out var refusal))
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: device {DeviceSourceId} reported a state that cannot be stored ({Reason}); skipping this update.",
                instanceId, update.DeviceSourceId, refusal);
            return null;
        }

        return new StorableState(rawForDb, stateElement, typedStateJson);
    }

    private async Task ApplyFreshStateAsync(
        List<HistoryRow> history, IngestedState state, DeviceReportAnswer.Accepted accepted, bool predatesOffline,
        CancellationToken cancellationToken)
    {
        var update = state.Update;
        if (MotionGateDecision.IsCameraType(state.Device.DeviceType) && update.CanonicalState is Reeve.Contracts.Devices.Canonical.CameraDevice camera)
        {
            await SignalPtzWindowIfMovedAsync(state, CameraStoredState.Read(accepted.ReplacedTypedStateJson), camera, cancellationToken);
        }

        if (!predatesOffline)
        {
            await ApplyCameraMotionStateAsync(update, state.Device, state.Resolution, cancellationToken);
        }

        if (state.CanonicalStateMap is not null && accepted.ReplacedTypedStateJson is not null && state.FromActiveSource)
        {
            RecordStateEvents(history, state.Device.Id, accepted.ReplacedTypedStateJson, state.ActiveDescriptor,
                state.CanonicalStateMap, update.SourceObservedAtUtc, update.CapturedAtUtc);
        }
    }

    private async Task SignalPtzWindowIfMovedAsync(
        IngestedState state, CameraStoredState replaced, Reeve.Contracts.Devices.Canonical.CameraDevice camera,
        CancellationToken cancellationToken)
    {
        var declaresPtzMoving = state.ReportingDescriptor?.Capabilities.Any(c => c.Key == "camera.ptzMoving") == true;
        var reported = new CameraPtzMembers(camera.Pan, camera.Tilt, camera.Zoom, camera.PtzPreset, camera.PtzMoving);
        if (CameraPtzSignal.ShouldSignal(declaresPtzMoving, replaced.HadState, replaced.Ptz, reported))
        {
            await SignalPtzWindowAsync(state.Resolution.LogicalDeviceId,
                state.Update.SourceObservedAtUtc ?? state.Update.CapturedAtUtc, cancellationToken);
        }
    }

    private void CollectTelemetry(List<TelemetryReading> readings, IngestedState applied)
    {
        var update = applied.Update;
        if (update.StateOnly)
        {
            return;
        }

        var origin = new StateReadingOrigin(
            applied.Device.Id, applied.Resolution.DeviceSourceId, update.CapturedAtUtc, update.SourceObservedAtUtc);
        if (applied.CanonicalStateMap is not null && update.CanonicalState is { } canonicalForTelemetry)
        {
            DeviceStateTelemetry.CollectCanonicalTelemetry(
                readings, origin, applied.CanonicalStateMap, applied.ActiveDescriptor, canonicalForTelemetry.Type,
                canonicalForTelemetry.ReportedKeys);
            return;
        }

        _telemetry.CollectRawTelemetry(readings, origin, update.DeviceSourceId, applied.Storable.StateElement);
    }

    private void QueueStatePublishes(StateBatch batch, IngestedState applied, DeviceReportAnswer.Accepted accepted)
    {
        var update = applied.Update;
        var device = applied.Device;
        var now = update.CapturedAtUtc;
        _channelWarnings.LogUndeclaredStateChannels(applied.Resolution.DeviceSourceId,
            update.CanonicalState, applied.ReportingDescriptor);
        var ttl = DeviceFreshnessLabel.ResolveTtl(device.DeviceType, freshness, device.FreshnessTtlSecondsOverride);
        if (!applied.FromActiveSource)
        {
            QueueSourceStatePublish(batch, applied, ttl);
            return;
        }

        var stateChanged = new DeviceStateChangedEvent(
            device.Id,
            applied.Storable.StateElement,
            now,
            now,
            ComputeStatePushFreshness(device.Availability, now, update.CanonicalState?.LastUpdateUtc, ttl, telemetryIngest.SourceTimeWindow),
            device.DeviceType,
            CanonicalState: applied.CanonicalStateMap)
        {
            DeviceSourceId = applied.Resolution.DeviceSourceId,
            Silent = false,
            SourceCanonicalState = applied.ReportingCanonicalStateMap,
            SourceState = applied.Storable.StateElement,
        };
        batch.Notifications.Add(new QueuedRealtimePush(
            PushStateChanged(batch.RealtimeNotifier, stateChanged),
            RealtimeStatePushBytes(Encoding.UTF8.GetByteCount(update.StateJson), applied.CanonicalStateMap, applied.ReportingCanonicalStateMap)));

        QueueActiveSourceFeedPublishes(batch, applied, accepted);
    }

    private void QueueSourceStatePublish(StateBatch batch, IngestedState applied, TimeSpan ttl)
    {
        var update = applied.Update;
        var now = update.CapturedAtUtc;
        var health = applied.Device.SourceOf(applied.Resolution.DeviceSourceId)?.Health;
        var sourceChanged = new DeviceSourceStateChangedEvent(
            applied.Device.Id,
            applied.Resolution.DeviceSourceId,
            applied.Storable.StateElement,
            now,
            now,
            ComputeStatePushFreshness(ActiveSourceSelection.AvailabilityOf(health), now, update.CanonicalState?.LastUpdateUtc, ttl, telemetryIngest.SourceTimeWindow),
            applied.ReportingCanonicalStateMap);
        batch.Notifications.Add(new QueuedRealtimePush(
            PushSourceStateChanged(batch.RealtimeNotifier, sourceChanged),
            RealtimeStatePushBytes(Encoding.UTF8.GetByteCount(update.StateJson), applied.ReportingCanonicalStateMap, null)));
    }

    private void QueueActiveSourceFeedPublishes(
        StateBatch batch, IngestedState applied, DeviceReportAnswer.Accepted accepted)
    {
        var update = applied.Update;
        var device = applied.Device;
        var now = update.CapturedAtUtc;
        var switched = batch.StatePublishedBySwitchedDevice.ContainsKey(device.Id);
        var activeDescriptor = applied.ActiveDescriptor;
        var carriedCanonicalState = update.CanonicalState is { } canonicalForCarry
            ? Automations.Triggers.CanonicalCapabilityValueReader.BuildAll(
                CanonicalDeviceStateReader.From(canonicalForCarry), activeDescriptor)
            : null;

        var snapshot = new DeviceStateSnapshot(
            device.Id, device.ActiveExternalId, applied.Storable.RawForDb ?? string.Empty, now,
            SourceTimestampUtc: update.SourceObservedAtUtc)
        {
            CanonicalState = carriedCanonicalState,
        };
        var stateWrite = Automations.Triggers.DeviceStateWriteBuilder.For(
            fromActiveSource: true, applied.Resolution.DeviceSourceId,
            accepted.StateVersion, update.CanonicalState is not null, accepted.ReplacedTypedStateJson, activeDescriptor, switched);
        var replacedTextBytes = stateWrite?.Replaced is null ? 0 : Encoding.UTF8.GetByteCount(accepted.ReplacedTypedStateJson!);
        batch.FeedPublishes.Add(PublishState(deviceStateFeed, snapshot, stateWrite, deviceIngest.QueueItemOverheadBytes + replacedTextBytes));

        if (update.CanonicalState is { } canonicalForSnapshot && applied.CanonicalStateMap is not null)
        {
            var typedSnapshot = TypedDeviceSnapshots.Build(
                device.Id, device.ActiveExternalId, device.DeviceType, device.Availability,
                CanonicalDeviceStateReader.From(canonicalForSnapshot), now, activeDescriptor);
            batch.FeedPublishes.Add(PublishTypedState(typedDeviceStateFeed, typedSnapshot, applied.CanonicalStateMap,
                new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(
                    applied.Resolution.DeviceSourceId, accepted.StateVersion, accepted.WaitingRuns), deviceIngest.QueueItemOverheadBytes));
            if (switched)
            {
                batch.StatePublishedBySwitchedDevice[device.Id] = true;
            }
        }
    }

    private sealed record StateBatch(
        IPluginDeviceRuntimeService RuntimeService,
        IDeviceRealtimeNotifier RealtimeNotifier,
        DeviceIngestBatch DeviceViews,
        List<QueuedRealtimePush> Notifications,
        List<QueuedFeedPublish> FeedPublishes,
        Dictionary<Guid, bool> StatePublishedBySwitchedDevice,
        List<TelemetryReading> Readings,
        List<HistoryRow> History,
        TelemetryLastValues LastValues);

    private void RecordStateEvents(
        List<HistoryRow> history,
        Guid logicalDeviceId,
        string replacedTypedStateJson,
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> currentMap,
        DateTimeOffset? sourceObservedAtUtc,
        DateTimeOffset capturedAtUtc)
    {
        if (!StateEventDiff.HoldsRecordableValue(currentMap))
        {
            return;
        }

        using var replaced = JsonDocument.Parse(replacedTypedStateJson);
        if (CanonicalDeviceStateReader.ReadTypedState(replaced) is not { } replacedState)
        {
            return;
        }

        var diff = StateEventDiff.Between(CanonicalDeviceStateMap.Build(replacedState, descriptor), currentMap);
        foreach (var refused in diff.Refused)
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: the change of {Key} on device {LogicalDeviceId} was not recorded because its key is {KeyLength} characters or its value {ValueLength}, over the {MaxKey} and {MaxValue} the state event columns hold; the other changes of the batch were kept.",
                instanceId, refused.Key[..Math.Min(refused.Key.Length, DeviceStateEvent.MaxStatePropertyLength)], logicalDeviceId,
                refused.KeyLength, refused.ValueLength, DeviceStateEvent.MaxStatePropertyLength, DeviceStateEvent.MaxValueLength);
        }

        if (diff.Changes.Count == 0)
        {
            return;
        }

        var occurredAt = TelemetrySampleIdentity.RecordedAt(sourceObservedAtUtc, capturedAtUtc, null, telemetryIngest.SourceTimeWindow).At;
        foreach (var change in diff.Changes)
        {
            history.Add(new HistoryRow.Change(new DeviceStateEvent(
                Guid.NewGuid(), logicalDeviceId, occurredAt, change.Key, change.Previous, change.Current, pluginTypeId)));
        }
    }

    public async Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken)
    {
        if (RefusedAfterDispose(nameof(DeviceAvailabilityChangedAsync))) return;
        LogPluginInstanceAvailabilityChanged(logger, instanceId, deviceSourceId, online);
        using var scope = serviceScopeFactory.CreateScope();
        var deviceLock = GetDeviceLock(deviceSourceId);
        await deviceLock.WaitAsync(cancellationToken);
        try
        {
            await RecordAvailabilityLockedAsync(scope.ServiceProvider, deviceSourceId, online, cancellationToken);
        }
        finally
        {
            deviceLock.Release();
        }
    }

    private async Task RecordAvailabilityLockedAsync(IServiceProvider services, string deviceSourceId, bool online, CancellationToken cancellationToken)
    {
        var runtimeService = services.GetRequiredService<IPluginDeviceRuntimeService>();
        var now = services.GetRequiredService<ISystemClock>().UtcNow;

        if (!online)
        {
            await StopMotionRepeaterAsync(deviceSourceId);
        }

        var logicalResolution = await _sources.ResolveOwnedSourceAsync(runtimeService, deviceSourceId, cancellationToken);
        if (logicalResolution == null)
        {
            _health.ForgetOffline(_sources.CanonicalSourceKey(deviceSourceId));
            return;
        }

        await RequireAnsweringGrainAsync(services.GetRequiredService<ILiveDeviceStates>(), logicalResolution, cancellationToken);

        if (!online)
        {
            _health.MarkOffline(deviceSourceId, now);
        }

        var healthResult = await _health.RecordSourceHealthIfChangedAsync(
            runtimeService,
            deviceSourceId,
            logicalResolution,
            online ? ContractSourceHealth.Online : ContractSourceHealth.Offline,
            now,
            DeferLogicalDevicePush,
            cancellationToken);

        if (healthResult.ActiveSourceSwitched)
        {
            QueueSwitches([logicalResolution.LogicalDeviceId]);
        }
    }

    private static Task RequireAnsweringGrainAsync(
        ILiveDeviceStates liveStates, PluginDeviceRuntimeResolution source, CancellationToken cancellationToken) =>
        liveStates.ReadAsync([new AskedDevice(source.LogicalDeviceId, [source.DeviceSourceId])], cancellationToken);

    private Task StopMotionRepeaterAsync(string sourceIdentifier) => _motionRepeaters.StopAsync(_sources.CanonicalSourceKey(sourceIdentifier));

    internal void CacheLogicalSource(string sourceId, PluginDeviceRuntimeResolution resolution, string? alias = null) =>
        _sources.CacheLogicalSource(sourceId, resolution, alias);

    private static string NormalizeSourceUniqueKey(string? sourceTopic, string sourceId)
    {
        return string.IsNullOrWhiteSpace(sourceTopic) ? sourceId.Trim() : sourceTopic.Trim();
    }

    internal static string ComputeFreshness(DeviceAvailability availability, DateTimeOffset now, DateTimeOffset? observedAtUtc, TimeSpan labelTtl)
        => DeviceFreshnessLabel.Compute(availability, observedAtUtc, now, labelTtl);

    internal static string ComputeStatePushFreshness(
        DeviceAvailability availability, DateTimeOffset now, DateTimeOffset? sourceObservedAtUtc, TimeSpan labelTtl, TimeSpan sourceTimeWindow)
        => ComputeFreshness(availability, now, TelemetrySampleIdentity.NotAheadOfCapture(sourceObservedAtUtc, now, sourceTimeWindow) ?? now, labelTtl);

    internal static string GetDeviceType(TypedDiscoveredDevice device)
    {
        return device switch
        {
            DiscoveredLightDevice => DeviceTypes.Light,
            DiscoveredSwitchDevice => DeviceTypes.Switch,
            DiscoveredOutletDevice => DeviceTypes.Outlet,
            DiscoveredSensorDevice => DeviceTypes.Sensor,
            DiscoveredClimateDevice => DeviceTypes.Climate,
            DiscoveredCoverDevice => DeviceTypes.Cover,
            DiscoveredLockDevice => DeviceTypes.Lock,
            DiscoveredFanDevice => DeviceTypes.Fan,
            DiscoveredSmokeCoDetectorDevice => DeviceTypes.SmokeCoDetector,
            DiscoveredGasDetectorDevice => DeviceTypes.GasDetector,
            DiscoveredValveDevice => DeviceTypes.Valve,
            DiscoveredSceneControllerDevice => DeviceTypes.SceneController,
            DiscoveredCameraDevice => DeviceTypes.Camera,
            DiscoveredCoordinatorDevice => DeviceTypes.Coordinator,
            DiscoveredSirenDevice => DeviceTypes.Siren,
            DiscoveredHumidifierDevice => DeviceTypes.Humidifier,
            DiscoveredWaterHeaterDevice => DeviceTypes.WaterHeater,
            DiscoveredVacuumDevice => DeviceTypes.Vacuum,
            DiscoveredMediaPlayerDevice => DeviceTypes.MediaPlayer,
            DiscoveredAlarmControlPanelDevice => DeviceTypes.AlarmControlPanel,
            DiscoveredChimeDevice => DeviceTypes.Chime,
            DiscoveredApplianceDevice => DeviceTypes.Appliance,
            DiscoveredAirPurifierDevice => DeviceTypes.AirPurifier,
            DiscoveredEvChargerDevice => DeviceTypes.EvCharger,
            _ => CanonicalDeviceType.Unknown.ToString()
        };
    }

    internal static CapabilityAvailabilityDescriptor? DeserializeDescriptorForPush(JsonDocument? descriptorJson) =>
        Reeve.Infrastructure.Devices.DeviceProjection.DeserializeAvailabilityDescriptor(descriptorJson);


    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: device event {EventType} from {SourceId}.")]
    private static partial void LogPluginInstanceDeviceEvent(ILogger logger, Guid instanceId, string eventType, string sourceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: contributed device event {EventType} onto {DeviceId}.")]
    private static partial void LogPluginInstanceContributedDeviceEvent(ILogger logger, Guid instanceId, string eventType, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: refused {Member} because its event sink is disposed.")]
    private static partial void LogRefusedAfterDispose(ILogger logger, Guid instanceId, string member);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin instance {InstanceId}: the work that waited when its event sink ended was not finished within {Bound} and is dropped: {States} device states to write, {Announcements} to announce to automations and helpers, {Pushes} live updates to send.")]
    private static partial void LogWaitingWorkDropped(ILogger logger, Guid instanceId, TimeSpan bound, int states, int announcements, int pushes);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: device discovered {SourceId} ({DeviceType}).")]
    private static partial void LogPluginInstanceDeviceDiscovered(ILogger logger, Guid instanceId, string sourceId, string deviceType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: the report for {SourceId} moved it to device {DeviceId}; the collapse of {ReplacedSources} is queued as a separate model change.")]
    private static partial void LogCollapseDeferred(ILogger logger, Guid instanceId, string sourceId, Guid deviceId, string replacedSources);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: collapse into {DeviceId} (event {EventId}) replaced sources {Sources} of devices {OldDevices}, retired {Retired}, channel map {Map}.")]
    private static partial void LogCollapseApplied(ILogger logger, Guid instanceId, Guid deviceId, string eventId, string sources, string oldDevices, string retired, string map);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Plugin instance {InstanceId}: buffering state change for {SourceId}.")]
    private static partial void LogPluginInstanceBufferingStateChange(ILogger logger, Guid instanceId, string sourceId);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Plugin instance {InstanceId}: buffering canonical state change for {SourceId}.")]
    private static partial void LogPluginInstanceBufferingCanonicalState(ILogger logger, Guid instanceId, string sourceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: capability descriptor declared for {SourceId} ({DeviceType}, {Count} capabilities).")]
    private static partial void LogPluginInstanceCapabilityDescriptorDeclared(ILogger logger, Guid instanceId, string sourceId, Reeve.Contracts.Devices.Canonical.DeviceType deviceType, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: device removed {SourceId}.")]
    private static partial void LogPluginInstanceDeviceRemoved(ILogger logger, Guid instanceId, string sourceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: device state processing recovered after {Passes} failed passes.")]
    internal static partial void LogStateProcessingRecovered(ILogger logger, Guid instanceId, int passes);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: processing batch of {Count} state updates.")]
    private static partial void LogProcessingStateBatch(ILogger logger, Guid instanceId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: device {DeviceSourceId} sent a vendor payload that is not a storable JSON document; the canonical state is applied without it.")]
    private static partial void LogVendorPayloadDiscarded(ILogger logger, Guid instanceId, string deviceSourceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: source {SourceId} no longer belongs to logical device {LogicalDeviceId} (deleted or merged while its batch ran); this state update was skipped.")]
    private static partial void LogSourceLeftLogicalDevice(ILogger logger, Guid instanceId, string sourceId, Guid logicalDeviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: an older report than the held state of {SourceId} was refused and its state-value publishes suppressed (incoming source time {IncomingAt:o}); telemetry append still proceeds.")]
    private static partial void LogStaleReorderRejected(ILogger logger, Guid instanceId, string sourceId, DateTimeOffset? incomingAt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: availability changed for {SourceId}: {Online}.")]
    private static partial void LogPluginInstanceAvailabilityChanged(ILogger logger, Guid instanceId, string sourceId, bool online);
}
