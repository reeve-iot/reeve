using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Data.Common;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using StackExchange.Redis;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Application.Onboarding;
using Reeve.Contracts;
using Reeve.Domain.Entities;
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
using DeclaredChannelNumbersHelper = Reeve.Contracts.Devices.Canonical.DeclaredChannelNumbersHelper;
using CapabilityKind = Reeve.Contracts.Devices.Canonical.CapabilityKind;
using CanonicalCapabilityStateValue = Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue;
using ChannelDeclaration = Reeve.Contracts.Devices.Canonical.ChannelDeclaration;
using CanonicalUnmappedProperty = Reeve.Contracts.Devices.Canonical.CanonicalUnmappedProperty;
using UnmappedPropertyValueType = Reeve.Contracts.Devices.Canonical.UnmappedPropertyValueType;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Building;
using Reeve.Contracts.Devices.Canonical.Generated;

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
    private readonly IPluginDeviceOwnershipIndex ownershipIndex;
    private readonly AutomationFreshnessOptions freshness;
    private readonly TelemetryIngestOptions telemetryIngest;
    private readonly DeviceIngestOptions deviceIngest;
    private readonly Reeve.Application.Telemetry.DomainMetrics? metrics;
    private readonly DeviceReportRejectionAlerts reportRejections;
    private const int MaxStateBatchSize = 50;

    private const int MaxDeviceStateJsonDepth = 24;

    private const int StateUpdateCapacity = 10000;
    private readonly Channel<QueuedStateUpdate> _stateUpdateChannel = Channel.CreateBounded<QueuedStateUpdate>(new BoundedChannelOptions(StateUpdateCapacity) { FullMode = BoundedChannelFullMode.Wait });
    private readonly DeviceIngestQueueBudget _queueBudget;
    private readonly RealtimePushQueueBudget _realtimeBudget;
    private readonly object _stateQueueGate = new();
    private readonly Channel<bool> _workSignal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly ConcurrentDictionary<string, QueuedStateUpdate> _latestDroppedStates = new();
    private readonly ConcurrentDictionary<string, long> _latestStateSequences = new();
    private const int MaxPoisonStateRetries = 3;
    private const long FailureLogIntervalMs = 60_000;
    internal static readonly TimeSpan FailedPassRetryDelay = TimeSpan.FromSeconds(1);
    private long _queuedStateBytes;
    private long _queueSequence;
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;
    private readonly Task _processingTask;

    private const int FeedMirrorCapacity = 10000;
    private const int RealtimePushCapacity = 10000;
    private const int RealtimeLogicalDevicePushBytes = 4096;
    private const int RealtimeCanonicalValueBytes = 128;
    private readonly RealtimePushQueue _realtimePushes;
    private readonly Channel<QueuedFeedPublish> _feedMirrorChannel;
    private readonly Task _feedMirrorTask;
    private int _pendingFeedPublishes;
    private readonly Channel<bool> _feedWakeSignal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private long _queuedFeedBytes;
    private readonly ConcurrentDictionary<FeedKey, QueuedFeedPublish> _latestDroppedFeedPublishes = new();
    private readonly ConcurrentDictionary<FeedKey, long> _latestFeedSequences = new();

    private int _pendingStateUpdates;

    private int _parkedLoops;

    internal int ParkedLoopCount => Volatile.Read(ref _parkedLoops);

    internal int PendingStateUpdateCount =>
        Volatile.Read(ref _pendingStateUpdates) + Volatile.Read(ref _pendingFeedPublishes)
        + _latestDroppedStates.Count + _latestDroppedFeedPublishes.Count + _realtimePushes.Pending;

    internal int PendingRealtimePushCount => _realtimePushes.Pending;

    internal long QueuedStateBytes => Interlocked.Read(ref _queuedStateBytes);
    internal int UnreadStateUpdateCount => _stateUpdateChannel.Reader.Count;
    internal long QueuedFeedBytes => Interlocked.Read(ref _queuedFeedBytes);
    internal int LatestStateSequenceCount => _latestStateSequences.Count;
    internal int LatestFeedSequenceCount => _latestFeedSequences.Count;
    private long _droppedUpdateCount;
    internal long DroppedUpdateCount => Interlocked.Read(ref _droppedUpdateCount);
    internal Action<string, string, bool>? ProcessedStateUpdateObserver { get; set; }
    internal Func<CancellationToken, Task>? BeforeProcessBatchAsync { get; set; }
    internal Func<CancellationToken, Task>? AfterCommitBatchAsync { get; set; }

    private readonly StripedAsyncLock _deviceLocks = new();
    internal StripedAsyncLock DeviceLocks => _deviceLocks;
    private SemaphoreSlim GetDeviceLock(string sourceId) => _deviceLocks.For(CanonicalSourceKey(sourceId));
    private ITelemetryLastValueStore? _telemetryLastValueStore;
    private readonly ConcurrentDictionary<string, PluginDeviceRuntimeResolution> _knownLogicalSources = new();
    internal int KnownLogicalSourceCount => _knownLogicalSources.Count;
    private readonly object _aliasGate = new();
    private readonly Dictionary<string, string> _aliasBySourceId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sourceIdByAlias = new(StringComparer.Ordinal);
    internal int OfflineReportCount => _offlineSince.Count;
    internal int KnownAliasCount { get { lock (_aliasGate) return _aliasBySourceId.Count; } }
    private readonly DeviceIngestViewCache _ingestViewCache;
    private readonly TelemetryStreamPredecessors _streamPredecessors = new();
    private static readonly TimeSpan HealthDedupTtl = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, (ContractSourceHealth Health, DateTimeOffset CachedAtUtc)> _lastKnownHealth = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _offlineSince = new(StringComparer.Ordinal);
    private readonly UndeclaredChannelWarningLog _undeclaredChannelWarningLog = new();
    private readonly ConcurrentDictionary<string, byte> _collapseWithoutDescriptorWarned = new(StringComparer.Ordinal);
    private readonly CameraMotionRepeaters _motionRepeaters;
    private readonly TimeProvider _timeProvider;
    private const string CurrentStateUpsertStatement = """
        INSERT INTO core.device_current_states
            (device_source_id, raw_payload_json, typed_state_json, "CapturedAtUtc", "LastSeenAtUtc", source_observed_at_utc, state_version)
        SELECT @device_source_id, @raw_payload_json, @typed_state_json, @captured_at, @captured_at, @source_observed_at, 1
        FROM core.device_sources source
        WHERE source."Id" = @device_source_id AND source."LogicalDeviceId" = @logical_device_id
            ON CONFLICT (device_source_id) DO UPDATE SET
            raw_payload_json = EXCLUDED.raw_payload_json,
            typed_state_json = EXCLUDED.typed_state_json,
            "CapturedAtUtc" = EXCLUDED."CapturedAtUtc",
            "LastSeenAtUtc" = EXCLUDED."LastSeenAtUtc",
            source_observed_at_utc = EXCLUDED.source_observed_at_utc,
            state_version = core.device_current_states.state_version + 1
        WHERE core.device_current_states.source_observed_at_utc IS NULL
           OR EXCLUDED.source_observed_at_utc IS NULL
           OR EXCLUDED.source_observed_at_utc >= core.device_current_states.source_observed_at_utc
        """;
    private const string CurrentStateUpsertSql = CurrentStateUpsertStatement + """

        RETURNING state_version AS "StateVersion",
            old.typed_state_json::text AS "OldTypedStateJson"
        """;
    internal const string CurrentStateUpsertCameraSql = CurrentStateUpsertStatement + """

        RETURNING state_version AS "StateVersion",
            old.typed_state_json::text AS "OldTypedStateJson",
            CASE WHEN jsonb_typeof(old.typed_state_json -> 'pan') = 'number' THEN (old.typed_state_json ->> 'pan')::double precision END AS "OldPan",
            CASE WHEN jsonb_typeof(old.typed_state_json -> 'tilt') = 'number' THEN (old.typed_state_json ->> 'tilt')::double precision END AS "OldTilt",
            CASE WHEN jsonb_typeof(old.typed_state_json -> 'zoom') = 'number' THEN (old.typed_state_json ->> 'zoom')::double precision END AS "OldZoom",
            CASE WHEN jsonb_typeof(old.typed_state_json -> 'ptzPreset') = 'string' THEN old.typed_state_json ->> 'ptzPreset' END AS "OldPtzPreset",
            CASE WHEN jsonb_typeof(old.typed_state_json -> 'ptzMoving') = 'boolean' THEN (old.typed_state_json ->> 'ptzMoving')::boolean END AS "OldPtzMoving",
            old.typed_state_json IS NOT NULL AS "OldHadState"
        """;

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
        this.ownershipIndex = ownershipIndex ?? NoOpOwnershipIndex.Instance;
        this.freshness = ResolveFreshnessOptions(serviceScopeFactory);
        this.telemetryIngest = ResolveTelemetryIngestOptions(serviceScopeFactory);
        this.deviceIngest = ResolveDeviceIngestOptions(serviceScopeFactory);
        _queueBudget = ResolveQueueBudget(serviceScopeFactory);
        _realtimeBudget = ResolveRealtimeBudget(serviceScopeFactory);
        this.metrics = ResolveMetrics(serviceScopeFactory);
        reportRejections = new DeviceReportRejectionAlerts(instanceId,
            new Repairs.PluginIssueRegistry(instanceId, serviceScopeFactory, systemClock, logger, ResolveAlertBus(serviceScopeFactory)),
            ResolveOpenAlertReader(serviceScopeFactory), systemClock, logger);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _motionRepeaters = new CameraMotionRepeaters(instanceId, serviceScopeFactory, ingestViewCache, _timeProvider, logger);

        _feedMirrorChannel = Channel.CreateBounded<QueuedFeedPublish>(
            new BoundedChannelOptions(FeedMirrorCapacity) { FullMode = BoundedChannelFullMode.Wait });
        _feedMirrorTask = Task.Run(() => DrainFeedMirrorLoopAsync(_cts.Token), CancellationToken.None);
        _realtimePushes = new RealtimePushQueue(
            RealtimePushCapacity, deviceIngest.SinkQueueByteBudget, _realtimeBudget, deviceIngest.RealtimeProcessQueueByteBudget,
            reason => RecordQueueDrop("realtime", reason), logger, instanceId);
        _processingTask = Task.Run(() => ProcessUpdatesLoopAsync(_cts.Token), CancellationToken.None);
    }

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

        @event = SanitisePayload(@event, deviceSourceId);

        using var scope = serviceScopeFactory.CreateScope();
        var runtimeService = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();

        var resolution = await ResolveOwnedSourceAsync(runtimeService, deviceSourceId, cancellationToken);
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

        @event = SanitisePayload(@event, logicalDeviceId.ToString());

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

        var occurredAtUtc = TelemetrySampleIdentity.NotAheadOfCapture(
            @event.OccurredAtUtc, systemClock.UtcNow, telemetryIngest.SourceTimeWindow)!.Value;
        await edgePublisher.PublishAsync(
            scope, logicalDeviceId, @event with { OccurredAtUtc = occurredAtUtc }, rawPayload, observedAtUtc, cancellationToken);
    }

    private Reeve.Contracts.DeviceEventOccurredEvent SanitisePayload(
        Reeve.Contracts.DeviceEventOccurredEvent @event,
        string deviceSourceId)
    {
        var payload = @event.Payload;

        var eventId = NormaliseOptional(payload.EventId);
        if (!string.Equals(eventId, payload.EventId, StringComparison.Ordinal))
        {
            payload = payload with { EventId = eventId };
        }

        var plate = NormaliseOptional(payload.Plate);
        if (!string.Equals(plate, payload.Plate, StringComparison.Ordinal))
        {
            payload = payload with { Plate = plate };
        }

        if (plate is { Length: > DeviceEventLog.MaxPlateLength })
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: device event {EventType} from {SourceId} reported a plate of {Length} characters, longer than the {Max} the history column holds; the plate was dropped and the event delivered without it.",
                instanceId, @event.EventType, deviceSourceId, plate.Length, DeviceEventLog.MaxPlateLength);
            payload = payload with { Plate = null };
        }

        var soundClass = NormaliseOptional(payload.SoundClass);
        if (!string.Equals(soundClass, payload.SoundClass, StringComparison.Ordinal))
        {
            payload = payload with { SoundClass = soundClass };
        }

        if (!IsInUnitRange(payload.Confidence))
        {
            WarnOutOfRange(@event.EventType, deviceSourceId, nameof(payload.Confidence), payload.Confidence!.Value,
                "The plugin is likely reporting a percentage where a fraction is expected.");
            payload = payload with { Confidence = null };
        }

        if (!IsInUnitRange(payload.PlateScore))
        {
            WarnOutOfRange(@event.EventType, deviceSourceId, nameof(payload.PlateScore), payload.PlateScore!.Value,
                "The plate itself is kept; only the reader's score is dropped.");
            payload = payload with { PlateScore = null };
        }

        return ReferenceEquals(payload, @event.Payload) ? @event : @event with { Payload = payload };
    }

    private static string? NormaliseOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsInUnitRange(double? value)
        => value is null || (value.Value >= 0.0 && value.Value <= 1.0);

    private void WarnOutOfRange(string eventType, string deviceSourceId, string member, double value, string hint)
        => logger.LogWarning(
            "Plugin instance {InstanceId}: device event {EventType} from {SourceId} reported {Member} {Value}, outside the documented 0..1 range; the value was dropped and the event delivered without it. {Hint}",
            instanceId, eventType, deviceSourceId, member, value, hint);

    private bool RefusedAfterDispose(string member)
    {
        if (Volatile.Read(ref _disposed) == 0)
            return false;
        LogPluginInstanceRefusedBecauseEvent(logger, instanceId, member);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _motionRepeaters.DisposeAsync();
        await _cts.CancelAsync();
        _stateUpdateChannel.Writer.TryComplete();
        _feedMirrorChannel.Writer.TryComplete();
        _workSignal.Writer.TryComplete();
        _feedWakeSignal.Writer.TryComplete();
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
        await _realtimePushes.DisposeAsync();
        lock (_stateQueueGate)
        {
            while (_stateUpdateChannel.Reader.TryRead(out var state)) ReleaseState(state);
            while (_feedMirrorChannel.Reader.TryRead(out var feed)) ReleaseFeedPublish(feed);
        }
        _cts.Dispose();
    }

    private static readonly Dictionary<string, string> MetricUnits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["battery"] = "%",
        ["humidity"] = "%",
        ["temperature"] = "°C",
        ["local_temperature"] = "°C",
        ["occupied_heating_setpoint"] = "°C",
        ["power"] = "W",
        ["energy"] = "kWh",
        ["voltage"] = "V",
        ["current"] = "A",
        ["linkquality"] = "lqi"
    };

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
        var systemClock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var realtimeNotifier = scope.ServiceProvider.GetRequiredService<IDeviceRealtimeNotifier>();

        var now = systemClock.UtcNow;
        var sourceTopic = NormalizeSourceUniqueKey(device.SourceTopic, device.SourceId);
        var deviceType = GetDeviceType(device);
        var friendlyName = string.IsNullOrWhiteSpace(device.FriendlyName) ? sourceTopic : device.FriendlyName.Trim();

        string? firmwareVersion = null;
        if (device is DiscoveredCoordinatorDevice coord) firmwareVersion = coord.FirmwareVersion?.StateKey;

        var droppedOptionMetadata = new List<string>();
        var descriptor = BuildCapabilityDescriptor(device, droppedOptionMetadata);
        if (await RejectOrAcceptReportAsync(device.SourceId, descriptor, cancellationToken).ConfigureAwait(false)) return null;

        foreach (var drop in droppedOptionMetadata)
        {
            logger.LogWarning("Plugin instance {InstanceId}: option metadata dropped for {SourceId}: {Reason}",
                instanceId, device.SourceId, drop);
        }

        var capabilities = DeviceCapabilityRows.FromDescriptor(descriptor).ToList();
        var registration = await runtimeService.SyncDiscoveredDeviceAsync(
            new PluginDeviceRuntimeDiscoveryRequest(
                instanceId,
                device.SourceId,
                sourceTopic,
                deviceType,
                friendlyName,
                firmwareVersion)
            {
                FriendlyNameIsFallback = string.IsNullOrWhiteSpace(device.FriendlyName),
                DescriptorFollows = descriptor is not null,
            },
            capabilities.Select(c => new ContractDeviceCapabilityDto(c.Key, c.DisplayName, c.IsControllable)).ToList(),
            ContractSourceHealth.Online,
            DeferLogicalDevicePush,
            cancellationToken);

        DeviceModelGateResult? redescribeResult = null;
        if (registration != null)
        {
            CacheLogicalSource(device.SourceId, registration, sourceTopic);

            var deviceLock = GetDeviceLock(device.SourceId);
            var correlatedDeviceId = registration.LogicalDeviceId;
            await deviceLock.WaitAsync(cancellationToken);
            try
            {
                var effectiveRegistration = registration;
                DeviceModelGateResult? appliedResult = null;
                if (descriptor is not null)
                {
                    var gate = scope.ServiceProvider.GetRequiredService<IDeviceModelGate>();
                    var collapse = CollapseRequestOf(device, replacedSourceIds);
                    appliedResult = collapse is not null
                        ? await gate.ApplyCollapsingAsync(registration.DeviceSourceId, origin, descriptor, collapse, redescribeJobId, cancellationToken).ConfigureAwait(false)
                        : redescribeJobId is { } jobId
                        ? await gate.ApplyRedescribeAsync(registration.DeviceSourceId, descriptor, jobId, cancellationToken).ConfigureAwait(false)
                        : await gate.ApplyAsync(registration.DeviceSourceId, origin, descriptor, cancellationToken).ConfigureAwait(false);
                    if (redescribeJobId is not null) redescribeResult = appliedResult;
                    if (appliedResult.Collapse is { } collapsed)
                        await AfterCollapseAsync(runtimeService, scope.ServiceProvider, collapsed, cancellationToken).ConfigureAwait(false);
                    if (appliedResult.CollapseDeferred is { } deferred && logger.IsEnabled(LogLevel.Information))
                    {
                        var replacedSources = string.Join(", ", deferred.ReplacedSourceIds);
                        LogPluginInstanceReportMovedDevice(logger, instanceId, device.SourceId, deferred.ReportingDeviceId, replacedSources);
                    }
                    if (appliedResult.Rehome is { } rehome)
                    {
                        effectiveRegistration = registration with { LogicalDeviceId = rehome.TargetDeviceId };
                        correlatedDeviceId = rehome.TargetDeviceId;
                        CacheLogicalSource(device.SourceId, effectiveRegistration, sourceTopic);
                        await runtimeService.NotifyRehomedAsync(rehome.OldDeviceId, rehome.TargetDeviceId, DeferLogicalDevicePush, cancellationToken);
                    }
                }
                else if (CollapseRequestOf(device, replacedSourceIds) is not null && _collapseWithoutDescriptorWarned.TryAdd(device.SourceId, 0))
                {
                    logger.LogWarning("Plugin instance {InstanceId}: {SourceId} ({DeviceType}) names replaced sources but has no capability descriptor, so no collapse runs.",
                        instanceId, device.SourceId, device.GetType().Name);
                }

                var logicalDevice = await dbContext.LogicalDevices.SingleAsync(d => d.Id == effectiveRegistration.LogicalDeviceId, cancellationToken);
                var sourceDeviceType = await dbContext.DeviceSources
                    .Where(source => source.Id == effectiveRegistration.DeviceSourceId)
                    .Select(source => source.DeviceType)
                    .SingleAsync(cancellationToken);
                ownershipIndex.Upsert(device.SourceId.Trim(), new OwnedDevice(instanceId, logicalDevice.Id, sourceDeviceType));

                if (!await dbContext.PluginInstances.AnyAsync(instance => instance.Id == instanceId, cancellationToken))
                {
                    logger.LogWarning(
                        "Plugin instance {InstanceId}: skipping capability descriptor persist for logical device {LogicalDeviceId} because the plugin instance no longer exists.",
                        instanceId,
                        logicalDevice.Id);
                    return null;
                }

                await DeviceCapabilityRows.SyncAsync(dbContext, logicalDevice.Id, effectiveRegistration.DeviceSourceId, capabilities, cancellationToken);

                if (descriptor is not null)
                {
                    await PublishCapabilityDescriptorAsync(dbContext, realtimeNotifier, effectiveRegistration, appliedResult!.Descriptor, now, cancellationToken);
                }
            }
            finally
            {
                deviceLock.Release();
            }

            try
            {
                var correlation = scope.ServiceProvider.GetRequiredService<IOnboardingCorrelationService>();
                await correlation.CorrelateDeviceAsync(
                    instanceId, device.SourceId, correlatedDeviceId.ToString(), cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Plugin instance {InstanceId}: onboarding correlation for device {SourceId} failed; device discovery is unaffected.",
                    instanceId, device.SourceId);
            }
        }
        return redescribeResult;
    }

    private async Task AfterCollapseAsync(IPluginDeviceRuntimeService runtimeService, IServiceProvider services,
        DeviceModelCollapseResult collapsed, CancellationToken cancellationToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            var sources = string.Join(", ", collapsed.RemovedSources.Select(removed => removed.ExternalId));
            var oldDevices = string.Join(", ", collapsed.OldDeviceIds);
            var retired = string.Join(", ", collapsed.RetiredDeviceIds);
            var map = string.Join("; ", collapsed.Mapped.SelectMany(device => device.Mappings.Select(mapping =>
                    $"{device.OldDeviceId}:{mapping.OldChannelNumber?.ToString() ?? "whole"}->{mapping.NewChannelNumber}")));
            LogPluginInstanceCollapseIntoEvent(logger, instanceId, collapsed.NewDeviceId, collapsed.EventId, sources, oldDevices, retired, map);
        }
        foreach (var message in collapsed.Ignored)
            logger.LogWarning("Plugin instance {InstanceId}: collapse into {DeviceId} could not carry a mapping: {Reason}", instanceId, collapsed.NewDeviceId, message);
        foreach (var removed in collapsed.RemovedSources)
        {
            ForgetLogicalSource(removed.ExternalId);
            ownershipIndex.Remove(instanceId, removed.ExternalId);
            _lastKnownHealth.TryRemove(removed.ExternalId, out _);
            _offlineSince.TryRemove(removed.ExternalId.Trim(), out _);
            await reportRejections.ClearAsync(removed.ExternalId, cancellationToken).ConfigureAwait(false);
        }
        _streamPredecessors.Forget(collapsed.RemovedSources.Select(removed => removed.SourceId).ToList());
        foreach (var oldDeviceId in collapsed.OldDeviceIds)
        {
            try { await runtimeService.NotifyRehomedAsync(oldDeviceId, collapsed.NewDeviceId, DeferLogicalDevicePush, cancellationToken).ConfigureAwait(false); }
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
        Enqueue(new DeviceStateUpdate(deviceSourceId, stateJson, now, SourceObservedAtUtc: sourceObservedAtUtc));

        return Task.CompletedTask;
    }

    private void Enqueue(DeviceStateUpdate update)
    {
        var bytes = Encoding.UTF8.GetByteCount(update.StateJson) + deviceIngest.QueueItemOverheadBytes;
        if (bytes > deviceIngest.SinkQueueByteBudget)
        {
            RecordQueueDrop("state", "oversized");
            return;
        }
        lock (_stateQueueGate)
        {
            var queued = new QueuedStateUpdate(update, Interlocked.Increment(ref _queueSequence), bytes);
            _latestStateSequences[update.DeviceSourceId] = queued.Sequence;
            if (_latestDroppedStates.TryGetValue(update.DeviceSourceId, out var recovery) && recovery.Sequence < queued.Sequence)
                _latestDroppedStates.TryRemove(update.DeviceSourceId, out _);
            Interlocked.Increment(ref _pendingStateUpdates);
            while (_stateUpdateChannel.Reader.Count >= StateUpdateCapacity || !CanReserveState(queued.Bytes)
                || !_queueBudget.TryReserve(queued.Bytes, deviceIngest.ProcessQueueByteBudget))
            {
                if (!DropOldestQueuedItem())
                {
                    Interlocked.Decrement(ref _pendingStateUpdates);
                    RecordQueueDrop("state", "budget");
                    SlotState(queued);
                    return;
                }
            }
            Interlocked.Add(ref _queuedStateBytes, queued.Bytes);
            queued.Reserved = 1;
            if (_stateUpdateChannel.Writer.TryWrite(queued))
                _workSignal.Writer.TryWrite(true);
            else
            {
                ReleaseState(queued);
                Interlocked.Decrement(ref _pendingStateUpdates);
            }
        }
    }

    private void SlotState(QueuedStateUpdate dropped)
    {
        _latestDroppedStates[dropped.Update.DeviceSourceId] = dropped with { StateOnly = true };
        _workSignal.Writer.TryWrite(true);
    }

    private bool CanReserveState(long bytes) => Interlocked.Read(ref _queuedStateBytes) + Interlocked.Read(ref _queuedFeedBytes) + bytes <= deviceIngest.SinkQueueByteBudget
        && _queueBudget.ReservedBytes + bytes <= deviceIngest.ProcessQueueByteBudget;

    private void ReleaseState(QueuedStateUpdate update)
    {
        if (Interlocked.Exchange(ref update.Reserved, 0) == 1)
        {
            Interlocked.Add(ref _queuedStateBytes, -update.Bytes);
            _queueBudget.Release(update.Bytes);
        }
    }

    private void DropQueuedState(QueuedStateUpdate dropped)
    {
        ReleaseState(dropped);
        Interlocked.Decrement(ref _pendingStateUpdates);
        RecordQueueDrop("state", "evicted");
        var isLatest = _latestStateSequences.TryGetValue(dropped.Update.DeviceSourceId, out var sequence)
            && sequence == dropped.Sequence;
        if (isLatest) SlotState(dropped);
        _latestStateSequences.TryRemove(new KeyValuePair<string, long>(dropped.Update.DeviceSourceId, dropped.Sequence));
    }

    private bool DropOldestQueuedItem()
    {
        var hasState = _stateUpdateChannel.Reader.TryPeek(out var state);
        var hasFeed = _feedMirrorChannel.Reader.TryPeek(out var feed);
        if (!hasState && !hasFeed) return false;
        if (hasState && (!hasFeed || state!.Sequence <= feed!.Sequence))
        {
            if (_stateUpdateChannel.Reader.TryRead(out var droppedState)) DropQueuedState(droppedState);
        }
        else if (_feedMirrorChannel.Reader.TryRead(out var droppedFeed))
        {
            DropFeedPublish(droppedFeed);
        }
        return true;
    }

    public Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (RefusedAfterDispose(nameof(DeviceStateChangedAsync))) return Task.CompletedTask;
        LogPluginInstanceBufferingCanonicalState(logger, instanceId, deviceSourceId);

        var now = systemClock.UtcNow;
        Enqueue(new DeviceStateUpdate(deviceSourceId, rawVendorPayload ?? string.Empty, now, state, state.LastUpdateUtc));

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
        var deviceLock = GetDeviceLock(deviceSourceId);
        await deviceLock.WaitAsync(cancellationToken);
        try
        {
            var logicalResolution = await ResolveOwnedSourceAsync(runtimeService, deviceSourceId, cancellationToken);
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
            if (applied.Rehome is { } rehome)
            {
                effectiveResolution = logicalResolution with { LogicalDeviceId = rehome.TargetDeviceId };
                CacheRehomedSource(effectiveResolution);
                ownershipIndex.Upsert(logicalResolution.ExternalId.Trim(), new OwnedDevice(instanceId, rehome.TargetDeviceId, descriptor.DeviceType.ToString()));
                await runtimeService.NotifyRehomedAsync(rehome.OldDeviceId, rehome.TargetDeviceId, DeferLogicalDevicePush, cancellationToken);
            }
            await PublishCapabilityDescriptorAsync(dbContext, realtimeNotifier, effectiveResolution, applied.Descriptor, now, cancellationToken);
        }
        finally
        {
            deviceLock.Release();
        }
    }

    private async Task PublishCapabilityDescriptorAsync(
        ReeveDbContext dbContext,
        IDeviceRealtimeNotifier realtimeNotifier,
        PluginDeviceRuntimeResolution resolution,
        CapabilityAvailabilityDescriptor descriptor,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var logicalDevice = await dbContext.LogicalDevices
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .Include(d => d.ChannelLabels)
            .SingleOrDefaultAsync(d => d.Id == resolution.LogicalDeviceId, cancellationToken);
        if (logicalDevice == null) return;
        await dbContext.Entry(logicalDevice).ReloadAsync(cancellationToken);

        var activeState = logicalDevice.CurrentState?.RawPayloadJson?.RootElement.Clone();
        var logicalDescriptor = logicalDevice.ActiveSourceId == resolution.DeviceSourceId
            ? descriptor
            : DeviceProjection.DeserializeAvailabilityDescriptor(logicalDevice.CurrentState?.CapabilityDescriptorJson);
        var canonicalState = CanonicalDeviceStateReader.Read(logicalDevice);
        var canonicalStateMap = canonicalState is null ? null : CanonicalDeviceStateMap.Build(canonicalState, logicalDescriptor);

        var reportingSource = logicalDevice.Sources.FirstOrDefault(s => s.Id == resolution.DeviceSourceId);
        var reportingCanonicalState = reportingSource is null ? null : CanonicalDeviceStateReader.Read(reportingSource);
        var reportingSourceState = reportingSource?.CurrentState?.RawPayloadJson?.RootElement.Clone();
        var reportingCanonicalStateMap = reportingCanonicalState is null
            ? null
            : CanonicalDeviceStateMap.Build(reportingCanonicalState, descriptor);

        var committedLastSeen = await dbContext.DeviceCurrentStates.AsNoTracking()
            .Where(state => state.DeviceSourceId == resolution.DeviceSourceId)
            .Select(state => (DateTimeOffset?)state.LastSeenAtUtc)
            .SingleOrDefaultAsync(cancellationToken);

        var stateBytes = (activeState?.GetRawText().Length ?? 0) + (reportingSourceState?.GetRawText().Length ?? 0);
        _realtimePushes.Enqueue(PushStateChanged(realtimeNotifier,
            new DeviceStateChangedEvent(
                logicalDevice.Id,
                activeState,
                now,
                committedLastSeen ?? now,
                ComputeFreshness(logicalDevice.Availability, now, logicalDevice.CurrentState?.LastSeenAtUtc, DeviceFreshnessLabel.ResolveTtl(logicalDevice.DeviceType, freshness, logicalDevice.FreshnessTtlSecondsOverride)),
                logicalDevice.DeviceType,
                AvailabilityDescriptor: CriticalCapabilityOverrides.Apply(
                    ChannelLabelOverrides.Apply(logicalDescriptor, logicalDevice.ChannelLabels),
                    logicalDevice.CriticalCapabilityKeysJson),
                CanonicalState: canonicalStateMap)
            {
                DeviceSourceId = resolution.DeviceSourceId,
                Silent = DeviceFreshnessLabel.IsSilent(logicalDevice.DeviceType, committedLastSeen ?? now, now, freshness),
                SourceAvailabilityDescriptor = descriptor,
                SourceCanonicalState = reportingCanonicalStateMap,
                SourceState = reportingSourceState,
            }),
            RealtimeStatePushBytes(stateBytes, canonicalStateMap, reportingCanonicalStateMap));
    }

    private async Task<bool> RejectOrAcceptReportAsync(string sourceId, CapabilityAvailabilityDescriptor? descriptor, CancellationToken cancellationToken)
    {
        var deviceLock = GetDeviceLock(sourceId);
        await deviceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (descriptor is not null && HasInvalidChannelDeclaration(descriptor, out var capabilityKey, out var reason))
            {
                LogInvalidChannelDeclaration(sourceId, descriptor, capabilityKey, reason);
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

    internal static bool HasInvalidChannelDeclaration(
        CapabilityAvailabilityDescriptor descriptor,
        out string capabilityKey,
        out string reason)
    {
        if (descriptor.Capabilities.Select(capability => capability.Key).Distinct(StringComparer.Ordinal).Count() != descriptor.Capabilities.Count)
        {
            capabilityKey = string.Empty;
            reason = "duplicate capability keys";
            return true;
        }
        var channelNumbers = new HashSet<int>();
        foreach (var capability in descriptor.Capabilities.Where(capability => capability.Kind == CapabilityKind.Channel))
        {
            var channelIds = new HashSet<string>(StringComparer.Ordinal);
            if (capability.Channels is { } channels)
            {
                if (channels.Count == 0)
                {
                    capabilityKey = capability.Key;
                    reason = "channel list has no declarations";
                    return true;
                }

                if (channels.GroupBy(channel => channel.Number).Any(group => group.Count() > 1))
                {
                    capabilityKey = capability.Key;
                    reason = "multiple declarations use the same channel number";
                    return true;
                }
                foreach (var channel in channels)
                {
                    if (!channelNumbers.Add(channel.Number))
                    {
                        capabilityKey = capability.Key;
                        reason = "channel numbers must be unique within a device";
                        return true;
                    }
                    if (channel.SourceId is not null && !channelIds.Add(channel.SourceId))
                    {
                        capabilityKey = capability.Key;
                        reason = "channel identities must be unique";
                        return true;
                    }
                }
            }
            else if (capability.ChannelLabels is null)
            {
                capabilityKey = capability.Key;
                reason = "channel capability has no declarations";
                return true;
            }
            else if (capability.ChannelLabels.Count == 0)
            {
                capabilityKey = capability.Key;
                reason = "channel labels have no declarations";
                return true;
            }
            else if (capability.ChannelLabels.GroupBy(label => label.Index).Any(group => group.Count() > 1))
            {
                capabilityKey = capability.Key;
                reason = "multiple channel labels use the same index";
                return true;
            }
            else
            {
                foreach (var label in capability.ChannelLabels)
                {
                    if (!channelNumbers.Add(label.Index))
                    {
                        capabilityKey = capability.Key;
                        reason = "channel numbers must be unique within a device";
                        return true;
                    }
                }
            }
        }

        capabilityKey = string.Empty;
        reason = string.Empty;
        return false;
    }

    public async Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken)
    {
        if (RefusedAfterDispose(nameof(DeviceRemovedAsync))) return;
        LogPluginInstanceDeviceRemoved(logger, instanceId, deviceSourceId);

        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var runtimeService = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();

        var deviceDeleted = false;
        var modelRemovalRecorded = false;
        var deviceLock = GetDeviceLock(deviceSourceId);
        await deviceLock.WaitAsync(cancellationToken);
        try
        {
            await reportRejections.ClearAsync(deviceSourceId, cancellationToken).ConfigureAwait(false);
            await StopMotionRepeaterAsync(deviceSourceId);
            var resolution = await ResolveLogicalSourceAsync(runtimeService, deviceSourceId, cancellationToken);
            if (resolution == null) return;

            var currentOwner = await dbContext.DeviceSources.AsNoTracking()
                .Where(item => item.Id == resolution.DeviceSourceId)
                .Select(item => EF.Property<Guid?>(item, "LogicalDeviceId"))
                .FirstOrDefaultAsync(cancellationToken);
            if (currentOwner is not { } ownerNow || !await dbContext.LogicalDevices.AnyAsync(d => d.Id == ownerNow, cancellationToken))
            {
                ForgetLogicalSource(deviceSourceId);
                ownershipIndex.Remove(instanceId, deviceSourceId);
                return;
            }

            LogicalDevice? logicalDevice = null;
            DeviceSource? source = null;
            var telemetryCacheSourceIds = new List<Guid>();
            IReadOnlyList<string> keptForMeters = [];

            await LogicalDeviceRemoval.RunAtomicallyAsync(dbContext, async () =>
            {
                var gate = scope.ServiceProvider.GetRequiredService<IDeviceModelGate>();
                await gate.LockForModelChangeAsync([resolution.DeviceSourceId], [], cancellationToken);
                var ownerId = await dbContext.DeviceSources.AsNoTracking()
                    .Where(item => item.Id == resolution.DeviceSourceId)
                    .Select(item => EF.Property<Guid>(item, "LogicalDeviceId"))
                    .FirstOrDefaultAsync(cancellationToken);
                if (ownerId == Guid.Empty) return;
                dbContext.ChangeTracker.Clear();
                await dbContext.Database.ExecuteSqlAsync(
                    $"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {ownerId} FOR UPDATE", cancellationToken);
                logicalDevice = await dbContext.LogicalDevices
                    .Include(d => d.Sources)
                    .ThenInclude(item => item.CurrentState)
                    .SingleOrDefaultAsync(d => d.Id == ownerId, cancellationToken);
                source = logicalDevice?.Sources.FirstOrDefault(s => s.PluginInstanceId == instanceId && s.ExternalId == deviceSourceId);
                if (logicalDevice is null || source is null) return;

                telemetryCacheSourceIds = logicalDevice.Sources.Count == 1
                    ? logicalDevice.Sources.Select(s => s.Id).ToList()
                    : [source.Id];

                if (logicalDevice.Sources.Count == 1)
                {
                    keptForMeters = await LogicalDeviceRemoval.MetersReadingFromAsync(dbContext,
                        dbContext.LogicalDevices.Where(item => item.Id == ownerId).Select(item => item.Id), cancellationToken);
                    if (keptForMeters.Count > 0) return;
                    var sourceIds = logicalDevice.Sources.Select(s => s.Id).ToList();
                    dbContext.DeviceCurrentStates.RemoveRange(await dbContext.DeviceCurrentStates.Where(s => sourceIds.Contains(s.DeviceSourceId)).ToListAsync(cancellationToken));
                    dbContext.DeviceCapabilities.RemoveRange(await dbContext.DeviceCapabilities.Where(c => c.LogicalDeviceId == logicalDevice.Id).ToListAsync(cancellationToken));
                    await dbContext.DeviceCommandLogs.Where(c => c.LogicalDeviceId == logicalDevice.Id).ExecuteDeleteAsync(cancellationToken);
                    dbContext.DeviceCloudExposures.RemoveRange(await dbContext.DeviceCloudExposures.Where(m => m.LogicalDeviceId == logicalDevice.Id).ToListAsync(cancellationToken));
                    dbContext.DeviceAccessOverrides.RemoveRange(await dbContext.DeviceAccessOverrides.Where(o => o.LogicalDeviceId == logicalDevice.Id).ToListAsync(cancellationToken));
                    await LogicalDeviceRemoval.DeleteMergeSuggestionsAsync(dbContext, logicalDevice.Id, cancellationToken);

                    await LogicalDeviceRemoval.RemoveAsync(dbContext, logicalDevice, cancellationToken);
                    deviceDeleted = true;
                }
                else
                {
                    await gate.RecordSourceRemovedInTransactionAsync(logicalDevice.Id, source.Id, cancellationToken);
                    modelRemovalRecorded = true;
                    dbContext.DeviceSources.Remove(logicalDevice.DetachSource(source.Id, DateTimeOffset.UtcNow));
                }

                await dbContext.SaveChangesAsync(cancellationToken);
            }, cancellationToken);
            if (modelRemovalRecorded) scope.ServiceProvider.GetRequiredService<IDeviceModelJobSignal>().Pulse();

            if (logicalDevice is null)
            {
                ForgetLogicalSource(deviceSourceId);
                ownershipIndex.Remove(instanceId, deviceSourceId);
                return;
            }

            if (source is null)
            {
                logger.LogWarning(
                    "Plugin instance {InstanceId}: refusing to remove source {SourceId} for logical device {LogicalDeviceId} because it's not owned by this plugin instance or not found.",
                    instanceId,
                    deviceSourceId,
                    logicalDevice.Id);
                return;
            }

            if (keptForMeters.Count > 0)
            {
                logger.LogWarning(
                    "Plugin instance {InstanceId}: source {SourceId} was reported removed, but utility meters read from logical device {LogicalDeviceId}; the device is kept and marked offline.",
                    instanceId, deviceSourceId, logicalDevice.Id);
                await RecordAvailabilityLockedAsync(scope.ServiceProvider, deviceSourceId, online: false, cancellationToken);
                await scope.ServiceProvider.GetRequiredService<IDeviceKeptForMetersAlerts>()
                    .KeptAsync(logicalDevice.Id, logicalDevice.FriendlyName, keptForMeters, cancellationToken);
                return;
            }

            if (deviceDeleted)
            {
                await AutomationModelBlock.ReleaseUnblockedAsync(dbContext, cancellationToken);
                scope.ServiceProvider.GetRequiredService<IDeviceHistorySweepSignal>().Request();

                await scope.ServiceProvider.GetRequiredService<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>()
                    .SyncDevicesAsync([logicalDevice.Id], cancellationToken);
            }

            _offlineSince.TryRemove(CanonicalSourceKey(deviceSourceId), out _);
            ForgetLogicalSource(deviceSourceId);
            ownershipIndex.Remove(instanceId, deviceSourceId);
            _lastKnownHealth.TryRemove(deviceSourceId, out _);

            _streamPredecessors.Forget(telemetryCacheSourceIds);
        }
        finally
        {
            deviceLock.Release();
        }
    }

    private async Task ProcessUpdatesLoopAsync(CancellationToken cancellationToken)
    {
        var batcher = new StateUpdateBatcher<QueuedStateUpdate>(
            _stateUpdateChannel.Reader, MaxStateBatchSize, deviceIngest.BatchWindow, TimeProvider.System);
        var poisonFailures = new Dictionary<string, int>();
        var failedPasses = 0;
        var lastFailureLogTicks = 0L;
        while (!cancellationToken.IsCancellationRequested)
        {
            var updates = new List<QueuedStateUpdate>();
            var committed = new StrongBox<bool>();
            try
            {
                try
                {
                    await WaitForStateWorkAsync(cancellationToken);
                    await batcher.ReadAsync(updates, cancellationToken, waitForFirst: false);
                    foreach (var item in updates) { ReleaseState(item); _latestStateSequences.TryRemove(new KeyValuePair<string, long>(item.Update.DeviceSourceId, item.Sequence)); }
                    if (!_latestDroppedStates.IsEmpty)
                    {
                        var newestInBatch = updates.GroupBy(x => x.Update.DeviceSourceId)
                            .ToDictionary(g => g.Key, g => g.Max(x => x.Sequence));
                        foreach (var pair in _latestDroppedStates.ToArray())
                        {
                            if (newestInBatch.TryGetValue(pair.Key, out var sequence) && sequence >= pair.Value.Sequence)
                            {
                                _latestDroppedStates.TryRemove(pair.Key, out _);
                                continue;
                            }
                            if (_latestDroppedStates.TryRemove(pair.Key, out var recovered))
                            {
                                Interlocked.Increment(ref _pendingStateUpdates);
                                _latestStateSequences.TryRemove(new KeyValuePair<string, long>(recovered.Update.DeviceSourceId, recovered.Sequence));
                                updates.Add(recovered with { StateOnly = true });
                            }
                        }
                    }
                    if (updates.Count == 0) continue;
                    metrics?.RecordDeviceIngestBatch(pluginTypeId, updates.Count);
                    await ProcessBatchAsync(updates.Select(x => x.StateOnly
                        ? x.Update with { StateOnly = true }
                        : x.Update).ToArray(), committed, cancellationToken);
                    foreach (var item in updates) poisonFailures.Remove(item.Update.DeviceSourceId);
                    if (failedPasses > 0)
                    {
                        LogPluginInstanceDeviceStateProcessing(logger, instanceId, failedPasses);
                        failedPasses = 0;
                    }
                }
                finally
                {
                    foreach (var item in updates) ReleaseState(item);
                    Interlocked.Add(ref _pendingStateUpdates, -updates.Count);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                failedPasses++;
                var now = Environment.TickCount64;
                if (failedPasses == 1)
                    logger.LogError(ex, "Plugin instance {InstanceId}: error in device state processing loop; retrying.", instanceId);
                else if (now - lastFailureLogTicks >= FailureLogIntervalMs)
                    logger.LogWarning("Plugin instance {InstanceId}: device state processing has failed {Passes} passes in a row; last error {Error}.", instanceId, failedPasses, ex.GetType().Name);
                if (failedPasses == 1 || now - lastFailureLogTicks >= FailureLogIntervalMs) lastFailureLogTicks = now;
                ReslotFailedBatch(updates, poisonFailures, ex, committed.Value, cancellationToken);
                await Task.Delay(FailedPassRetryDelay, _timeProvider, cancellationToken);
            }
        }
    }

    private void ReslotFailedBatch(
        List<QueuedStateUpdate> failed, Dictionary<string, int> poisonFailures, Exception error, bool committed, CancellationToken stopping)
    {
        if (committed)
        {
            foreach (var update in failed) poisonFailures.Remove(update.Update.DeviceSourceId);
            return;
        }
        var counts = !IsTransientStoreFailure(error, stopping);
        foreach (var group in failed.GroupBy(x => x.Update.DeviceSourceId))
        {
            var newest = group.MaxBy(x => x.Sequence)!;
            var source = group.Key;
            if (counts)
            {
                poisonFailures[source] = poisonFailures.GetValueOrDefault(source) + 1;
                if (poisonFailures[source] > MaxPoisonStateRetries)
                {
                    poisonFailures.Remove(source);
                    RecordQueueDrop("state", "failed");
                    continue;
                }
            }
            lock (_stateQueueGate)
            {
                var newerQueued = _latestStateSequences.TryGetValue(source, out var queued) && queued > newest.Sequence;
                var newerSlotted = _latestDroppedStates.TryGetValue(source, out var slotted) && slotted.Sequence >= newest.Sequence;
                if (!newerQueued && !newerSlotted) SlotState(newest);
            }
        }
    }

    internal static bool IsTransientStoreFailure(Exception error, CancellationToken stopping)
    {
        if (stopping.IsCancellationRequested) return true;
        var chain = FlattenExceptions(error);
        if (chain.Any(IsRejectedData)) return false;
        return chain.Any(IsStoreSideFailure);
    }

    private static List<Exception> FlattenExceptions(Exception error)
    {
        var all = new List<Exception>();
        var pending = new Stack<Exception>();
        pending.Push(error);
        while (pending.Count > 0 && all.Count < 32)
        {
            var e = pending.Pop();
            all.Add(e);
            if (e is AggregateException aggregate) foreach (var inner in aggregate.InnerExceptions) pending.Push(inner);
            else if (e.InnerException is { } next) pending.Push(next);
        }
        return all;
    }

    private static bool IsRejectedData(Exception e) =>
        e is PostgresException { SqlState: { Length: 5 } state }
        && (state.StartsWith("22", StringComparison.Ordinal) || state.StartsWith("23", StringComparison.Ordinal));

    private static bool IsStoreSideFailure(Exception e) => e switch
    {
        PostgresException pg => pg.IsTransient || pg.SqlState is "25006" or "57014"
            || pg.SqlState.StartsWith("08", StringComparison.Ordinal) || pg.SqlState.StartsWith("53", StringComparison.Ordinal)
            || pg.SqlState.StartsWith("57P", StringComparison.Ordinal),
        NpgsqlException => true,
        DbException { IsTransient: true } => true,
        TimeoutException or IOException or SocketException or OperationCanceledException => true,
        RedisConnectionException or RedisTimeoutException => true,
        _ => false,
    };

    private async Task WaitForStateWorkAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_stateUpdateChannel.Reader.Count > 0 || !_latestDroppedStates.IsEmpty) return;
            Interlocked.Increment(ref _parkedLoops);
            try
            {
                if (!await _workSignal.Reader.WaitToReadAsync(cancellationToken)) throw new OperationCanceledException(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _parkedLoops);
            }
            _workSignal.Reader.TryRead(out _);
        }
    }

    private async Task WaitForFeedWorkAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_feedMirrorChannel.Reader.Count > 0 || !_latestDroppedFeedPublishes.IsEmpty) return;
            Interlocked.Increment(ref _parkedLoops);
            try
            {
                if (!await _feedWakeSignal.Reader.WaitToReadAsync(cancellationToken)) throw new OperationCanceledException(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _parkedLoops);
            }
            _feedWakeSignal.Reader.TryRead(out _);
        }
    }

    private async Task DrainFeedMirrorLoopAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await WaitForFeedWorkAsync(cancellationToken);
            if (_feedMirrorChannel.Reader.TryRead(out var publish))
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await publish.Action(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Plugin instance {InstanceId}: error publishing to the device state feed.", instanceId);
                }
                finally
                {
                    ReleaseFeedPublish(publish);
                    _latestFeedSequences.TryRemove(new KeyValuePair<FeedKey, long>(publish.Key, publish.Sequence));
                    Interlocked.Decrement(ref _pendingFeedPublishes);
                }
            }
            await DrainLatestDroppedFeedPublishesAsync(cancellationToken);
        }
    }

    private async Task DrainLatestDroppedFeedPublishesAsync(CancellationToken cancellationToken)
    {
        if (_latestDroppedFeedPublishes.IsEmpty) return;
        foreach (var pair in _latestDroppedFeedPublishes.OrderBy(p => p.Value.Sequence).ToArray())
        {
            if (!_latestDroppedFeedPublishes.TryRemove(pair.Key, out var publish)) continue;
            _latestFeedSequences.TryRemove(new KeyValuePair<FeedKey, long>(publish.Key, publish.Sequence));
            Interlocked.Increment(ref _pendingFeedPublishes);
            try
            {
                var action = publish.Action;
                if (!cancellationToken.IsCancellationRequested && action is not null)
                {
                    await action(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Plugin instance {InstanceId}: error publishing recovered device state.", instanceId);
            }
            finally
            {
                Interlocked.Decrement(ref _pendingFeedPublishes);
            }
        }
    }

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

    private void EnqueueFeedPublishes(List<QueuedFeedPublish> feedPublishes)
    {
        lock (_stateQueueGate)
        {
            foreach (var original in feedPublishes)
            {
                if (original.Bytes > deviceIngest.SinkQueueByteBudget)
                {
                    RecordQueueDrop("feed", "oversized");
                    continue;
                }
                var publish = original with { Sequence = Interlocked.Increment(ref _queueSequence) };
                _latestFeedSequences[publish.Key] = publish.Sequence;
                _latestDroppedFeedPublishes.TryRemove(publish.Key, out _);
                Interlocked.Increment(ref _pendingFeedPublishes);
                while (_feedMirrorChannel.Reader.Count >= FeedMirrorCapacity
                    || Interlocked.Read(ref _queuedStateBytes) + Interlocked.Read(ref _queuedFeedBytes) + publish.Bytes > deviceIngest.SinkQueueByteBudget
                    || !_queueBudget.TryReserve(publish.Bytes, deviceIngest.ProcessQueueByteBudget))
                {
                    if (!DropOldestQueuedItem())
                    {
                        Interlocked.Decrement(ref _pendingFeedPublishes);
                        RecordQueueDrop("feed", "budget");
                        _latestDroppedFeedPublishes[publish.Key] = publish;
                        _feedWakeSignal.Writer.TryWrite(true);
                        goto NextPublish;
                    }
                }
                Interlocked.Add(ref _queuedFeedBytes, publish.Bytes);
                publish.Reserved = 1;
                if (_feedMirrorChannel.Writer.TryWrite(publish))
                    _feedWakeSignal.Writer.TryWrite(true);
                else
                {
                    ReleaseFeedPublish(publish);
                    Interlocked.Decrement(ref _pendingFeedPublishes);
                }
            NextPublish:;
            }
        }
    }

    internal void EnqueueFeedPublishForTest(string sourceId, Func<CancellationToken, Task> action, long bytes) =>
        EnqueueFeedPublishes([new QueuedFeedPublish(new FeedKey(false, sourceId), action, bytes, 0)]);

    private long _lastDropWarningTicks;

    private void RecordQueueDrop(string kind, string reason)
    {
        _queueBudget.RecordDropped();
        Interlocked.Increment(ref _droppedUpdateCount);
        metrics?.RecordDeviceIngestQueueDropped(kind, reason);
        var now = Environment.TickCount64;
        var previous = Interlocked.Read(ref _lastDropWarningTicks);
        if (now - previous >= 60_000 && Interlocked.CompareExchange(ref _lastDropWarningTicks, now, previous) == previous)
            logger.LogWarning("Plugin instance {InstanceId}: device ingest {QueueKind} queue dropped an item ({Reason}).", instanceId, kind, reason);
    }

    private void ReleaseFeedPublish(QueuedFeedPublish publish)
    {
        if (Interlocked.Exchange(ref publish.Reserved, 0) == 1)
        {
            Interlocked.Add(ref _queuedFeedBytes, -publish.Bytes);
            _queueBudget.Release(publish.Bytes);
        }
    }

    private void DropFeedPublish(QueuedFeedPublish publish)
    {
        ReleaseFeedPublish(publish);
        Interlocked.Decrement(ref _pendingFeedPublishes);
        RecordQueueDrop("feed", "evicted");
        if (_latestFeedSequences.TryGetValue(publish.Key, out var sequence) && sequence == publish.Sequence)
        {
            _latestDroppedFeedPublishes[publish.Key] = publish;
            _feedWakeSignal.Writer.TryWrite(true);
        }
        _latestFeedSequences.TryRemove(new KeyValuePair<FeedKey, long>(publish.Key, publish.Sequence));
    }

    private async Task ProcessBatchAsync(IReadOnlyCollection<DeviceStateUpdate> updates, StrongBox<bool> committed, CancellationToken cancellationToken)
    {
        if (updates.Count == 0) return;

        if (BeforeProcessBatchAsync is { } beforeProcessBatch)
            await beforeProcessBatch(cancellationToken);
        foreach (var update in updates)
            ProcessedStateUpdateObserver?.Invoke(update.DeviceSourceId, update.StateJson, update.StateOnly);

        LogPluginInstanceProcessingBatchState(logger, instanceId, updates.Count);

        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var runtimeService = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();
        var realtimeNotifier = scope.ServiceProvider.GetRequiredService<IDeviceRealtimeNotifier>();

        var notifications = new List<QueuedRealtimePush>();
        var feedPublishes = new List<QueuedFeedPublish>();
        var readings = new List<TelemetryReading>();
        var deviceViews = new DeviceIngestBatch(_ingestViewCache);

        foreach (var deviceGroup in updates.GroupBy(u => u.DeviceSourceId))
        {
            var deviceSourceId = deviceGroup.Key;
            var deviceLock = GetDeviceLock(deviceSourceId);
            await deviceLock.WaitAsync(cancellationToken);
            try
            {
                foreach (var update in deviceGroup)
                {
                    await ProcessSingleUpdateAsync(
                        dbContext,
                        runtimeService,
                        realtimeNotifier,
                        update,
                        deviceViews,
                        notifications,
                        feedPublishes,
                        readings,
                        cancellationToken);
                }
            }
            finally
            {
                deviceLock.Release();
            }
        }

        var deltaUsageSeries = readings.Count == 0
            ? FrozenSet<(Guid, string)>.Empty
            : scope.ServiceProvider.GetRequiredService<Utility.DeltaUsageMeterIndex>().Series;
        var plan = await PlanTelemetryBatchAsync(
            scope.ServiceProvider, readings, deltaUsageSeries, cancellationToken);
        var lastValues = ResolveTelemetryLastValueStore(scope.ServiceProvider);
        var telemetry = new TelemetryBatch();
        foreach (var row in plan.Rows)
        {
            WarnIfTextShortened(row.Reading);
            telemetry.Add(row.Sample);
        }

        await TelemetryAppendPlanner.CommitAsync(plan, lastValues, telemetryIngest, async () =>
        {
            if (!telemetry.IsEmpty || dbContext.ChangeTracker.HasChanges())
            {
                await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
                await dbContext.SaveChangesAsync(cancellationToken);
                await telemetry.WriteAsync(dbContext, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            committed.Value = true;
        });
        if (AfterCommitBatchAsync is { } afterCommit)
            await afterCommit(cancellationToken);

        EnqueueFeedPublishes(feedPublishes);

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

    private async Task ProcessSingleUpdateAsync(
        ReeveDbContext dbContext,
        IPluginDeviceRuntimeService runtimeService,
        IDeviceRealtimeNotifier realtimeNotifier,
        DeviceStateUpdate update,
        DeviceIngestBatch deviceViews,
        List<QueuedRealtimePush> notifications,
        List<QueuedFeedPublish> feedPublishes,
        List<TelemetryReading> readings,
        CancellationToken cancellationToken)
    {
        var deviceSourceId = update.DeviceSourceId;
        var stateJson = update.StateJson;
        var now = update.CapturedAtUtc;

        var logicalResolution = await ResolveOwnedSourceAsync(runtimeService, deviceSourceId, cancellationToken);
        if (logicalResolution != null)
        {
            var predatesOffline = PredatesOfflineReport(deviceSourceId, now);

            var healthResult = predatesOffline
                ? (HealthChanged: false, PersistedHealthDiffers: false)
                : await RecordSourceHealthIfChangedAsync(
                    runtimeService, deviceSourceId, logicalResolution, ContractSourceHealth.Online, now, cancellationToken,
                    DeferLogicalDevicePush);
            if (healthResult.PersistedHealthDiffers)
            {
                deviceViews.Evict(logicalResolution.LogicalDeviceId);
            }

            var device = await deviceViews.GetAsync(logicalResolution.LogicalDeviceId, cancellationToken);
            if (device is null)
            {
                InvalidateLogicalSourceOwner(deviceSourceId);
                await StopMotionRepeaterAsync(deviceSourceId);
            }

            if (device != null)
            {
                var rawRead = ReadRawState(stateJson, update.CanonicalState is not null, out var rawForDb, out var stateEl);
                if (rawRead == RawStateRead.Refused)
                {
                    logger.LogWarning(
                        "Plugin instance {InstanceId}: device {DeviceSourceId} reported an unparseable or too-deeply-nested (> {MaxDepth}) state payload; skipping this update.",
                        instanceId, deviceSourceId, MaxDeviceStateJsonDepth);
                    return;
                }
                if (rawRead == RawStateRead.VendorPayloadDiscarded)
                {
                    LogPluginInstanceDeviceSentVendor(logger, instanceId, deviceSourceId);
                }

                if (!TryPrepareStateText(rawForDb, update.CanonicalState, out var typedStateJson, out var refusal))
                {
                    logger.LogWarning(
                        "Plugin instance {InstanceId}: device {DeviceSourceId} reported a state that cannot be stored ({Reason}); skipping this update.",
                        instanceId, deviceSourceId, refusal);
                    return;
                }
                var sourceObservedAtUtc = TelemetrySampleIdentity.StateOrderingInstant(
                    update.CanonicalState?.LastUpdateUtc, now, telemetryIngest.SourceTimeWindow);

                long affected;
                string? replacedTypedStateJson = null;
                CameraStateUpsertResult? replacedPtz = null;
                try
                {
                    var upsertParameters = new object[]
                    {
                        new Npgsql.NpgsqlParameter("device_source_id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = logicalResolution.DeviceSourceId },
                        new Npgsql.NpgsqlParameter("logical_device_id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = logicalResolution.LogicalDeviceId },
                        new Npgsql.NpgsqlParameter("raw_payload_json", NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = (object?)rawForDb ?? DBNull.Value },
                        new Npgsql.NpgsqlParameter("typed_state_json", NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = (object?)typedStateJson ?? DBNull.Value },
                        new Npgsql.NpgsqlParameter("captured_at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = now },
                        new Npgsql.NpgsqlParameter("source_observed_at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = (object?)sourceObservedAtUtc ?? DBNull.Value },
                    };
                    if (MotionGateDecision.IsCameraType(device.DeviceType) && update.CanonicalState is Reeve.Contracts.Devices.Canonical.CameraDevice)
                    {
                        var replaced = (await dbContext.Database.SqlQueryRaw<CameraStateUpsertResult>(CurrentStateUpsertCameraSql, upsertParameters)
                            .ToListAsync(cancellationToken)).FirstOrDefault();
                        affected = replaced?.StateVersion ?? 0;
                        replacedPtz = replaced;
                        replacedTypedStateJson = replaced?.OldTypedStateJson;
                    }
                    else
                    {
                        var replaced = (await dbContext.Database.SqlQueryRaw<StateUpsertResult>(CurrentStateUpsertSql, upsertParameters)
                            .ToListAsync(cancellationToken)).FirstOrDefault();
                        affected = replaced?.StateVersion ?? 0;
                        replacedTypedStateJson = replaced?.OldTypedStateJson;
                    }
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
                {
                    affected = -1;
                }

                if (affected < 0 || (affected == 0 && !await SourceBelongsToAsync(dbContext, logicalResolution, cancellationToken)))
                {
                    deviceViews.Evict(logicalResolution.LogicalDeviceId);
                    InvalidateLogicalSourceOwner(deviceSourceId);
                    await StopMotionRepeaterAsync(deviceSourceId);
                    LogPluginInstanceSourceNoLonger(logger, instanceId, deviceSourceId, logicalResolution.LogicalDeviceId);
                    return;
                }

                var isStaleReorder = affected == 0;
                var stateVersion = affected;
                if (isStaleReorder)
                {
                    LogPluginInstanceDBRejectedOlder(logger, instanceId, deviceSourceId, sourceObservedAtUtc);
                }

                var activeDescriptor = device.ActiveDescriptor;
                var canonicalStateMap = update.CanonicalState is { } canonicalForMap
                    ? CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(canonicalForMap), activeDescriptor)
                    : null;

                var reportingDescriptor = device.ActiveSourceId == logicalResolution.DeviceSourceId
                    ? activeDescriptor
                    : device.DescriptorOf(logicalResolution.DeviceSourceId);

                if (!isStaleReorder && replacedPtz is { } replacedRow && update.CanonicalState is Reeve.Contracts.Devices.Canonical.CameraDevice camera)
                {
                    var declaresPtzMoving = reportingDescriptor?.Capabilities.Any(c => c.Key == "camera.ptzMoving") == true;
                    var reported = new CameraPtzMembers(camera.Pan, camera.Tilt, camera.Zoom, camera.PtzPreset, camera.PtzMoving);
                    if (CameraPtzSignal.ShouldSignal(declaresPtzMoving, replacedRow.OldHadState, replacedRow.Replaced, reported))
                    {
                        await SignalPtzWindowAsync(logicalResolution.LogicalDeviceId, update.SourceObservedAtUtc ?? now, cancellationToken);
                    }
                }

                if (!isStaleReorder && !predatesOffline)
                {
                    await ApplyCameraMotionStateAsync(update, device, logicalResolution, cancellationToken);
                }

                if (!isStaleReorder && canonicalStateMap is not null && replacedTypedStateJson is not null
                    && device.ActiveSourceId == logicalResolution.DeviceSourceId)
                {
                    RecordStateEvents(dbContext, device.Id, replacedTypedStateJson, activeDescriptor, canonicalStateMap, update.SourceObservedAtUtc, now);
                }

                var reportingCanonicalStateMap = device.ActiveSourceId == logicalResolution.DeviceSourceId
                    ? canonicalStateMap
                    : update.CanonicalState is { } canonicalForSourceMap
                        ? CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(canonicalForSourceMap), reportingDescriptor)
                        : null;

                if (!update.StateOnly && canonicalStateMap is not null && update.CanonicalState is { } canonicalForTelemetry)
                {
                    CollectCanonicalTelemetry(
                        readings, device.Id, logicalResolution.DeviceSourceId,
                        canonicalStateMap, activeDescriptor, canonicalForTelemetry.Type, update.SourceObservedAtUtc, now,
                        canonicalForTelemetry.ReportedKeys);
                }
                else if (!update.StateOnly)
                {
                    var currentValues = ExtractScalarValues(stateEl);
                    foreach (var metric in currentValues.Values)
                    {
                        if (metric.MetricName.Length > TelemetrySample.MaxMetricNameLength)
                        {
                            logger.LogWarning(
                                "Plugin instance {InstanceId}: device {DeviceSourceId} reported a metric name of {Length} characters, longer than the {Max} the telemetry column holds; that sample was dropped and the rest of the batch kept. A metric name is the series key, so it cannot be shortened without merging two series into one.",
                                instanceId, deviceSourceId, metric.MetricName.Length, TelemetrySample.MaxMetricNameLength);
                            continue;
                        }

                        readings.Add(new TelemetryReading(
                            new TelemetrySeriesKey(logicalResolution.DeviceSourceId, metric.MetricName),
                            device.Id,
                            metric switch
                            {
                                { NumericValue: not null } => TelemetryValueKind.Number,
                                { BoolValue: not null } => TelemetryValueKind.Bool,
                                _ => TelemetryValueKind.Text,
                            },
                            metric.ComparableValue,
                            metric.NumericValue,
                            metric.TextValue,
                            metric.BoolValue,
                            metric.Unit,
                            now,
                            update.SourceObservedAtUtc));
                    }
                }

                if (!isStaleReorder)
                {
                    LogUndeclaredStateChannels(logger, logicalResolution.DeviceSourceId,
                        update.CanonicalState, reportingDescriptor);
                    var stateChanged = new DeviceStateChangedEvent(
                        device.Id,
                        stateEl,
                        now,
                        now,
                        ComputeStatePushFreshness(device.Availability, now, update.CanonicalState?.LastUpdateUtc, DeviceFreshnessLabel.ResolveTtl(device.DeviceType, freshness, device.FreshnessTtlSecondsOverride), telemetryIngest.SourceTimeWindow),
                        device.DeviceType,
                        AvailabilityDescriptor: device.OutboundActiveDescriptor,
                        CanonicalState: canonicalStateMap)
                    {
                        DeviceSourceId = logicalResolution.DeviceSourceId,
                        Silent = false,
                        SourceAvailabilityDescriptor = reportingDescriptor,
                        SourceCanonicalState = reportingCanonicalStateMap,
                        SourceState = stateEl,
                    };
                    notifications.Add(new QueuedRealtimePush(
                        PushStateChanged(realtimeNotifier, stateChanged),
                        RealtimeStatePushBytes(Encoding.UTF8.GetByteCount(stateJson), canonicalStateMap, reportingCanonicalStateMap)));

                    if (device.ActiveSourceId == logicalResolution.DeviceSourceId)
                    {
                        var carriedCanonicalState = update.CanonicalState is { } canonicalForCarry
                            ? Automations.Triggers.CanonicalCapabilityValueReader.BuildAll(
                                CanonicalDeviceStateReader.From(canonicalForCarry), activeDescriptor)
                            : null;

                        var snapshot = new DeviceStateSnapshot(
                            device.Id, device.ActiveExternalId, rawForDb ?? string.Empty, now,
                            SourceTimestampUtc: update.CanonicalState?.LastUpdateUtc)
                        {
                            CanonicalState = carriedCanonicalState,
                        };
                        var stateWrite = Automations.Triggers.DeviceStateWriteBuilder.For(
                            fromActiveSource: true, logicalResolution.DeviceSourceId,
                            stateVersion, update.CanonicalState is not null, replacedTypedStateJson, activeDescriptor);
                        var replacedTextBytes = stateWrite?.Replaced is null ? 0 : Encoding.UTF8.GetByteCount(replacedTypedStateJson!);
                        feedPublishes.Add(PublishState(deviceStateFeed, snapshot, stateWrite, deviceIngest.QueueItemOverheadBytes + replacedTextBytes));

                        if (update.CanonicalState is { } canonicalForSnapshot && canonicalStateMap is not null)
                        {
                            var typedSnapshot = BuildTypedSnapshot(
                                device.Id, device.ActiveExternalId, device.DeviceType, device.Availability,
                                CanonicalDeviceStateReader.From(canonicalForSnapshot), now, activeDescriptor);
                            feedPublishes.Add(PublishTypedState(typedDeviceStateFeed, typedSnapshot, canonicalStateMap,
                                new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(logicalResolution.DeviceSourceId, stateVersion), deviceIngest.QueueItemOverheadBytes));
                        }
                    }
                }
            }
        }
    }

    private void RecordStateEvents(
        ReeveDbContext dbContext,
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
            dbContext.DeviceStateEvents.Add(new DeviceStateEvent(
                Guid.NewGuid(), logicalDeviceId, occurredAt, change.Key, change.Previous, change.Current, pluginTypeId));
        }
    }

    private static Task<bool> SourceBelongsToAsync(
        ReeveDbContext dbContext,
        PluginDeviceRuntimeResolution resolution,
        CancellationToken cancellationToken) =>
        dbContext.DeviceSources.AnyAsync(
            s => s.Id == resolution.DeviceSourceId && EF.Property<Guid?>(s, "LogicalDeviceId") == resolution.LogicalDeviceId,
            cancellationToken);

    private async Task<(bool HealthChanged, bool PersistedHealthDiffers)> RecordSourceHealthIfChangedAsync(
        IPluginDeviceRuntimeService runtimeService,
        string deviceSourceId,
        PluginDeviceRuntimeResolution resolution,
        ContractSourceHealth health,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        Action<Func<CancellationToken, Task>>? deferPush = null)
    {
        var persistedView = await _ingestViewCache.GetAsync(resolution.LogicalDeviceId, cancellationToken);
        var persistedHealth = persistedView?.Sources.FirstOrDefault(source => source.Id == resolution.DeviceSourceId)?.Health;
        var persistedHealthDiffers = ShouldEvictIngestView(persistedHealth, health);
        if (persistedHealth == (Reeve.Domain.Entities.SourceHealth)health
            && _lastKnownHealth.TryGetValue(deviceSourceId, out var last) && last.Health == health)
        {
            if (now - last.CachedAtUtc < HealthDedupTtl)
            {
                return (false, false);
            }

            var rowsAffected = await runtimeService.ReassertSourceHealthAsync(
                resolution.LogicalDeviceId,
                resolution.DeviceSourceId,
                health,
                now,
                cancellationToken);

            _lastKnownHealth[deviceSourceId] = (health, now);

            if (rowsAffected > 0)
            {
                await runtimeService.RecordSourceHealthAsync(
                    resolution.LogicalDeviceId,
                    resolution.DeviceSourceId,
                    health,
                    now,
                    deferPush,
                    cancellationToken);
            }

            return (rowsAffected > 0, persistedHealthDiffers);
        }

        await runtimeService.RecordSourceHealthAsync(
            resolution.LogicalDeviceId,
            resolution.DeviceSourceId,
            health,
            now,
            deferPush,
            cancellationToken);

        _lastKnownHealth[deviceSourceId] = (health, now);
        return (true, persistedHealthDiffers);
    }

    internal static bool ShouldEvictIngestView(Reeve.Domain.Entities.SourceHealth? persistedHealth, ContractSourceHealth reportedHealth) =>
        persistedHealth != (Reeve.Domain.Entities.SourceHealth)reportedHealth;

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
        var dbContext = services.GetRequiredService<ReeveDbContext>();
        var runtimeService = services.GetRequiredService<IPluginDeviceRuntimeService>();
        var realtimeNotifier = services.GetRequiredService<IDeviceRealtimeNotifier>();
        var now = services.GetRequiredService<ISystemClock>().UtcNow;
        if (!online)
        {
            _offlineSince.AddOrUpdate(CanonicalSourceKey(deviceSourceId), now, (_, previous) => previous > now ? previous : now);
            await StopMotionRepeaterAsync(deviceSourceId);
        }

        var logicalResolution = await ResolveOwnedSourceAsync(runtimeService, deviceSourceId, cancellationToken);
        if (logicalResolution == null)
        {
            _offlineSince.TryRemove(CanonicalSourceKey(deviceSourceId), out _);
        }
        else
        {
            var healthResult = await RecordSourceHealthIfChangedAsync(
                runtimeService,
                deviceSourceId,
                logicalResolution,
                online ? ContractSourceHealth.Online : ContractSourceHealth.Offline,
                now,
                cancellationToken,
                DeferLogicalDevicePush);

            if (!healthResult.HealthChanged)
            {
                return;
            }

            var logicalDevice = await dbContext.LogicalDevices
                .AsNoTracking()
                .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
                .SingleOrDefaultAsync(d => d.Id == logicalResolution.LogicalDeviceId, cancellationToken);

            if (logicalDevice != null)
            {
                var availabilityChanged = new DeviceAvailabilityChangedEvent(
                    logicalDevice.Id, logicalDevice.Availability.ToString(), logicalDevice.UpdatedAtUtc);
                _realtimePushes.Enqueue(
                    ct => realtimeNotifier.NotifyDeviceAvailabilityChangedAsync(availabilityChanged, ct), deviceIngest.QueueItemOverheadBytes);

                var projection = CanonicalLiveStateProjection.From(logicalDevice);
                if (projection is not null)
                {
                    var typedSnapshot = BuildTypedSnapshot(
                        logicalDevice.Id, logicalDevice.SourceId, logicalDevice.DeviceType, logicalDevice.Availability, projection.CanonicalState, now,
                        DeviceProjection.DeserializeAvailabilityDescriptor(logicalDevice.CurrentState?.CapabilityDescriptorJson));
                    EnqueueFeedPublishes([PublishTypedState(
                        typedDeviceStateFeed, typedSnapshot, projection.State,
                        new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(projection.SourceId, projection.Version),
                        deviceIngest.QueueItemOverheadBytes)]);
                }
            }
        }
    }

    internal static TypedDeviceSnapshot BuildTypedSnapshot(
        Guid logicalDeviceId,
        string activeExternalId,
        string deviceType,
        DeviceAvailability availability,
        CanonicalDeviceState canonicalState,
        DateTimeOffset now,
        CapabilityAvailabilityDescriptor? descriptor = null)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        var writtenKeys = new HashSet<string>(StringComparer.Ordinal);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();

        void Add(string key, object? value)
        {
            if (value != null)
            {
                writer.WritePropertyName(key);
                JsonSerializer.Serialize(writer, value, _snapshotSerializerOptions);
                writtenKeys.Add(key);
            }
        }

        switch (canonicalState.Device)
        {
            case Reeve.Contracts.Devices.Canonical.LightDevice light:
                Add("on", light.IsOn);
                Add("brightness", light.Brightness);
                Add("colorTemp", light.ColorTemperature);
                if (light.Color != null)
                {
                    Add("colorR", (int)light.Color.Red);
                    Add("colorG", (int)light.Color.Green);
                    Add("colorB", (int)light.Color.Blue);
                }
                break;
            case Reeve.Contracts.Devices.Canonical.SwitchDevice sw:
                foreach (var channel in sw.Channels)
                {
                    if (!IsDeclaredChannel(descriptor, "switch.channels", channel.Index)) continue;
                    Add(ChannelStateKey(channel.Index), channel.IsOn);
                }
                if (sw.Backlight != null)
                {
                    Add(BacklightStateKey, sw.Backlight.Value);
                }
                break;
            case Reeve.Contracts.Devices.Canonical.OutletDevice outlet:
                foreach (var channel in outlet.Channels)
                {
                    if (!IsDeclaredChannel(descriptor, "outlet.channels", channel.Index)) continue;
                    Add(ChannelStateKey(channel.Index), channel.IsOn);
                }
                var power = outlet.Power ?? outlet.Channels.Select(c => c.Power).FirstOrDefault(p => p != null);
                if (power != null)
                {
                    Add("power", power.Power);
                    Add("energy", power.Energy);
                    Add("voltage", power.Voltage);
                    Add("current", power.Current);
                }
                break;
            case Reeve.Contracts.Devices.Canonical.SensorDevice sensor:
                Add("temperature", sensor.Temperature);
                Add("humidity", sensor.Humidity);
                Add("illuminance", sensor.Illuminance);
                Add("pressure", sensor.Pressure);
                Add("motion", sensor.MotionDetected);
                Add("batteryLow", sensor.BatteryLow);
                Add("battery", sensor.BatteryLevel);
                Add("contactOpen", sensor.ContactOpen);
                Add("co2", sensor.Co2);
                Add("voc", sensor.Voc);
                Add("pm1", sensor.Pm1);
                Add("pm25", sensor.Pm25);
                Add("pm10", sensor.Pm10);
                Add("formaldehyde", sensor.Formaldehyde);
                Add("airQualityIndex", sensor.AirQualityIndex);
                Add("soilMoisture", sensor.SoilMoisture);
                Add("noise", sensor.Noise);
                Add("uvIndex", sensor.UvIndex);
                Add("power", sensor.Power);
                Add("energy", sensor.Energy);
                Add("voltage", sensor.Voltage);
                Add("current", sensor.Current);
                Add("occupancyDetected", sensor.OccupancyDetected);
                Add("presenceDetected", sensor.PresenceDetected);
                Add("leakDetected", sensor.LeakDetected);
                Add("vibrationDetected", sensor.VibrationDetected);
                Add("tamperDetected", sensor.TamperDetected);
                Add("gasDetected", sensor.GasDetected);
                break;
            case Reeve.Contracts.Devices.Canonical.ClimateDevice climate:
                Add("currentTemperature", climate.CurrentTemperature);
                Add("targetTemperature", climate.TargetTemperature);
                Add("mode", climate.Mode);
                Add("runningState", climate.RunningState);
                Add("batteryLow", climate.BatteryLow);
                Add("batteryLevel", climate.BatteryLevel);
                break;
            case Reeve.Contracts.Devices.Canonical.ValveDevice valve:
                Add("isOpen", valve.IsOpen);
                Add("state", valve.State);
                Add("position", valve.Position);
                Add("batteryLow", valve.BatteryLow);
                break;
            case Reeve.Contracts.Devices.Canonical.CoverDevice coverSnap:
                Add("position", coverSnap.Position);
                Add("state", coverSnap.State);
                Add("moving", coverSnap.Moving);
                Add("tiltAngle", coverSnap.TiltAngle);
                Add("tiltPercent", coverSnap.TiltPercent);
                Add("deviceClass", coverSnap.DeviceClass);
                Add("batteryLow", coverSnap.BatteryLow);
                break;
            case Reeve.Contracts.Devices.Canonical.LockDevice lockSnap:
                Add("lockState", lockSnap.LockState);
                Add("doorState", lockSnap.DoorState);
                Add("changedBy", lockSnap.ChangedBy);
                Add("batteryLevel", lockSnap.BatteryLevel);
                Add("batteryLow", lockSnap.BatteryLow);
                break;
            case Reeve.Contracts.Devices.Canonical.FanDevice fanSnap:
                Add("on", fanSnap.IsOn);
                Add("fanMode", fanSnap.FanMode);
                Add("percent", fanSnap.Percent);
                Add("presetMode", fanSnap.PresetMode);
                Add("oscillating", fanSnap.Oscillating);
                Add("direction", fanSnap.Direction);
                Add("batteryLow", fanSnap.BatteryLow);
                break;
            case Reeve.Contracts.Devices.Canonical.SmokeCoDetectorDevice detectorSnap:
                Add("endOfLife", detectorSnap.EndOfLife);
                Add("faultDetected", detectorSnap.FaultDetected);
                Add("muted", detectorSnap.Muted);
                Add("sensitivity", detectorSnap.Sensitivity);
                Add("alarmState", detectorSnap.AlarmState);
                break;
            case Reeve.Contracts.Devices.Canonical.GasDetectorDevice gasSnap:
                Add("gasDetected", gasSnap.GasDetected);
                Add("gasConcentration", gasSnap.GasConcentration);
                Add("testMode", gasSnap.TestMode);
                Add("batteryLow", gasSnap.BatteryLow);
                Add("endOfLife", gasSnap.EndOfLife);
                Add("faultDetected", gasSnap.FaultDetected);
                Add("muted", gasSnap.Muted);
                Add("sensitivity", gasSnap.Sensitivity);
                Add("alarmState", gasSnap.AlarmState);
                break;
            case Reeve.Contracts.Devices.Canonical.SirenDevice sirenSnap:
                Add("on", sirenSnap.IsOn);
                Add("tone", sirenSnap.Tone);
                Add("volume", sirenSnap.Volume);
                Add("duration", sirenSnap.Duration);
                Add("strobe", sirenSnap.Strobe);
                break;
            case Reeve.Contracts.Devices.Canonical.HumidifierDevice humidifierSnap:
                Add("on", humidifierSnap.IsOn);
                Add("currentHumidity", humidifierSnap.CurrentHumidity);
                Add("targetHumidity", humidifierSnap.TargetHumidity);
                Add("mode", humidifierSnap.Mode);
                Add("deviceClass", humidifierSnap.DeviceClass);
                Add("batteryLow", humidifierSnap.BatteryLow);
                break;
            case Reeve.Contracts.Devices.Canonical.WaterHeaterDevice waterHeaterSnap:
                Add("on", waterHeaterSnap.IsOn);
                Add("currentTemperature", waterHeaterSnap.CurrentTemperature);
                Add("targetTemperature", waterHeaterSnap.TargetTemperature);
                Add("mode", waterHeaterSnap.Mode);
                Add("awayMode", waterHeaterSnap.AwayMode);
                break;
            case Reeve.Contracts.Devices.Canonical.VacuumDevice vacuumSnap:
                Add("activity", vacuumSnap.Activity);
                Add("fanSpeed", vacuumSnap.FanSpeed);
                Add("batteryLevel", vacuumSnap.BatteryLevel);
                break;
            case Reeve.Contracts.Devices.Canonical.MediaPlayerDevice mediaSnap:
                Add("state", mediaSnap.State);
                Add("volume", mediaSnap.Volume);
                Add("muted", mediaSnap.IsMuted);
                Add("source", mediaSnap.Source);
                Add("soundMode", mediaSnap.SoundMode);
                Add("mediaTitle", mediaSnap.MediaTitle);
                Add("mediaArtist", mediaSnap.MediaArtist);
                Add("position", mediaSnap.Position);
                Add("duration", mediaSnap.Duration);
                break;
            case Reeve.Contracts.Devices.Canonical.AlarmControlPanelDevice alarmPanelSnap:
                Add("state", alarmPanelSnap.State);
                Add("batteryLow", alarmPanelSnap.BatteryLow);
                break;
            case Reeve.Contracts.Devices.Canonical.SceneControllerDevice sceneControllerSnap:
                Add("batteryLevel", sceneControllerSnap.BatteryLevel);
                Add("batteryLow", sceneControllerSnap.BatteryLow);
                break;
            case Reeve.Contracts.Devices.Canonical.CameraDevice cameraSnap:
                Add("streamState", cameraSnap.StreamState);
                Add("motion", cameraSnap.Motion);
                Add("motionDetection", cameraSnap.MotionDetection);
                Add("motionSensitivity", cameraSnap.MotionSensitivity);
                Add("privacyShutter", cameraSnap.PrivacyShutter);
                Add("livestreamPrivacy", cameraSnap.LivestreamPrivacy);
                Add("recordingPrivacy", cameraSnap.RecordingPrivacy);
                Add("recording", cameraSnap.Recording);
                Add("snapshotRecording", cameraSnap.SnapshotRecording);
                Add("nightVision", cameraSnap.NightVision);
                Add("nightVisionIllumination", cameraSnap.NightVisionIllumination);
                Add("hdrMode", cameraSnap.HdrMode);
                Add("imageFlipHorizontal", cameraSnap.ImageFlipHorizontal);
                Add("imageFlipVertical", cameraSnap.ImageFlipVertical);
                Add("imageRotation", cameraSnap.ImageRotation);
                Add("frameRate", cameraSnap.FrameRate);
                Add("pan", cameraSnap.Pan);
                Add("tilt", cameraSnap.Tilt);
                Add("zoom", cameraSnap.Zoom);
                Add("ptzPreset", cameraSnap.PtzPreset);
                Add("ptzMoving", cameraSnap.PtzMoving);
                Add("microphoneMuted", cameraSnap.MicrophoneMuted);
                Add("microphoneVolume", cameraSnap.MicrophoneVolume);
                Add("microphoneAgc", cameraSnap.MicrophoneAgc);
                Add("speakerMuted", cameraSnap.SpeakerMuted);
                Add("speakerVolume", cameraSnap.SpeakerVolume);
                Add("twoWayTalk", cameraSnap.TwoWayTalk);
                Add("statusLight", cameraSnap.StatusLight);
                Add("statusLightBrightness", cameraSnap.StatusLightBrightness);
                Add("chimeEnabled", cameraSnap.ChimeEnabled);
                Add("chimeSound", cameraSnap.ChimeSound);
                break;
        }

        if (canonicalState.Device.UnmappedProperties != null)
        {
            foreach (var prop in canonicalState.Device.UnmappedProperties)
            {
                if (writtenKeys.Contains(prop.Key))
                {
                    continue;
                }

                if (TryWriteUnmappedValue(writer, prop))
                {
                    writtenKeys.Add(prop.Key);
                }
            }
        }

        writer.WriteEndObject();
        writer.Flush();

        var root = JsonElement.Parse(buffer.WrittenSpan, new JsonDocumentOptions { MaxDepth = 65 });
        var props = new Dictionary<string, JsonElement>(writtenKeys.Count);
        foreach (var property in root.EnumerateObject())
        {
            props[property.Name] = property.Value;
        }

        return new TypedDeviceSnapshot(
            logicalDeviceId,
            activeExternalId,
            deviceType,
            availability == DeviceAvailability.Online,
            props,
            now);
    }

    private static bool IsDeclaredChannel(CapabilityAvailabilityDescriptor? descriptor, string key, int number)
    {
        var capability = descriptor?.Capabilities.FirstOrDefault(candidate =>
            candidate.Kind == CapabilityKind.Channel && string.Equals(candidate.Key, key, StringComparison.Ordinal));
        return capability is not null
            && DeclaredChannelNumbersHelper.GetDeclaredNumbers(capability)?.Contains(number) == true;
    }

    private void LogUndeclaredStateChannels(
        ILogger logger,
        Guid sourceId,
        CanonicalContracts.CanonicalDevice? state,
        CapabilityAvailabilityDescriptor? descriptor)
    {
        var (key, numbers) = state switch
        {
            CanonicalContracts.SwitchDevice device => ("switch.channels", device.Channels.Select(channel => channel.Index)),
            CanonicalContracts.OutletDevice device => ("outlet.channels", device.Channels.Select(channel => channel.Index)),
            CanonicalContracts.SceneControllerDevice device => ("scenecontroller.channels", (device.Buttons ?? Array.Empty<CanonicalContracts.ButtonChannel>()).Select(channel => channel.Index)),
            _ => (null, Enumerable.Empty<int>()),
        };
        if (key is null) return;
        var descriptorIdentity = SerializeChannelWarningDescriptor(descriptor);
        var declared = descriptor?.Capabilities.FirstOrDefault(capability =>
            capability.Kind == CapabilityKind.Channel && string.Equals(capability.Key, key, StringComparison.Ordinal));
        var declaredNumbers = declared is null
            ? (IReadOnlySet<int>)new HashSet<int>()
            : DeclaredChannelNumbersHelper.GetDeclaredNumbers(declared) ?? new HashSet<int>();
        foreach (var number in numbers.Where(number => !declaredNumbers.Contains(number)))
        {
            _undeclaredChannelWarningLog.LogIfNew(sourceId.ToString(), descriptorIdentity, $"state:{key}:{number}",
                () => logger.LogWarning("Channel state anomaly for source {SourceId}, capability {CapabilityKey}: state number {ChannelNumber} is not declared by its descriptor and is ignored.",
                    sourceId, key, number));
        }
    }

    private void LogInvalidChannelDeclaration(string sourceId, CapabilityAvailabilityDescriptor descriptor,
        string capabilityKey, string reason)
    {
        _undeclaredChannelWarningLog.LogIfNew(sourceId, SerializeChannelWarningDescriptor(descriptor),
            $"invalid:{capabilityKey}",
            () => logger.LogWarning("Plugin instance {InstanceId}: rejected invalid channel declaration for source {SourceId}, capability {CapabilityKey}: {Reason}.",
                instanceId, sourceId, capabilityKey, reason));
    }

    private static string SerializeChannelWarningDescriptor(CapabilityAvailabilityDescriptor? descriptor) =>
        descriptor is null ? string.Empty : JsonSerializer.Serialize(descriptor,
            Reeve.Contracts.Devices.Canonical.CapabilityDescriptorSerialization.Options);

    private static string ChannelStateKey(int index) => index <= 0 ? "state" : $"state_l{index + 1}";

    private const string BacklightStateKey = "backlight_mode";

    private static bool TryWriteUnmappedValue(Utf8JsonWriter writer, CanonicalUnmappedProperty prop)
    {
        var raw = prop.CurrentValue;
        if (raw is null)
        {
            return false;
        }

        switch (prop.ValueType)
        {
            case UnmappedPropertyValueType.Boolean:
                if (!bool.TryParse(raw, out var b))
                {
                    return false;
                }
                writer.WritePropertyName(prop.Key);
                JsonSerializer.Serialize(writer, b);
                return true;
            case UnmappedPropertyValueType.Number:
                if (!double.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var n)
                    || !double.IsFinite(n))
                {
                    return false;
                }
                writer.WritePropertyName(prop.Key);
                JsonSerializer.Serialize(writer, n);
                return true;
            case UnmappedPropertyValueType.Json:
                JsonDocument? doc;
                try
                {
                    doc = JsonDocument.Parse(raw);
                }
                catch (JsonException)
                {
                    doc = null;
                }

                writer.WritePropertyName(prop.Key);
                if (doc is null)
                {
                    JsonSerializer.Serialize(writer, raw);
                }
                else
                {
                    using (doc)
                    {
                        doc.RootElement.WriteTo(writer);
                    }
                }
                return true;
            default:
                writer.WritePropertyName(prop.Key);
                JsonSerializer.Serialize(writer, raw);
                return true;
        }
    }

    private static readonly JsonSerializerOptions _snapshotSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private async Task<PluginDeviceRuntimeResolution?> ResolveLogicalSourceAsync(
        IPluginDeviceRuntimeService runtimeService,
        string sourceIdentifier,
        CancellationToken cancellationToken)
    {
        if (_knownLogicalSources.TryGetValue(sourceIdentifier, out var cached))
        {
            return cached;
        }

        var sourceId = sourceIdentifier;
        string? aliasAtLookup = null;
        lock (_aliasGate)
        {
            if (_sourceIdByAlias.TryGetValue(sourceIdentifier.Trim(), out var ownerSourceId))
            {
                sourceId = ownerSourceId;
                if (_knownLogicalSources.TryGetValue(ownerSourceId, out var ownerCached))
                {
                    return ownerCached;
                }
            }

            _aliasBySourceId.TryGetValue(sourceId, out aliasAtLookup);
        }

        if (_ingestViewCache.IsUnknownSource(instanceId, sourceId))
        {
            return null;
        }

        var lookupToken = _ingestViewCache.LookupToken;
        var resolved = await runtimeService.FindByExternalIdAsync(instanceId, sourceId, cancellationToken);
        if (resolved != null)
        {
            lock (_aliasGate)
            {
                _knownLogicalSources[sourceId] = resolved;
                if (_aliasBySourceId.TryGetValue(sourceId, out var currentAlias))
                {
                    _knownLogicalSources[currentAlias] = resolved;
                }
            }
        }
        else
        {
            _ingestViewCache.RememberUnknownSource(instanceId, sourceId, lookupToken);
            if (aliasAtLookup is not null)
            {
                lock (_aliasGate)
                {
                    if (_aliasBySourceId.TryGetValue(sourceId, out var currentAlias) && currentAlias == aliasAtLookup)
                    {
                        DropAliasOf(sourceId);
                    }
                }
            }
        }

        return resolved;
    }

    private async Task<PluginDeviceRuntimeResolution?> ResolveOwnedSourceAsync(
        IPluginDeviceRuntimeService runtimeService,
        string sourceIdentifier,
        CancellationToken cancellationToken)
    {
        var resolution = await ResolveLogicalSourceAsync(runtimeService, sourceIdentifier, cancellationToken);
        if (resolution is null)
        {
            return null;
        }

        var view = await _ingestViewCache.GetAsync(resolution.LogicalDeviceId, cancellationToken);
        if (view is not null && view.Sources.Any(source => source.Id == resolution.DeviceSourceId))
        {
            return resolution;
        }

        InvalidateLogicalSourceOwner(sourceIdentifier);
        return await ResolveLogicalSourceAsync(runtimeService, sourceIdentifier, cancellationToken);
    }

    internal void CacheLogicalSource(string sourceId, PluginDeviceRuntimeResolution resolution, string? alias = null)
    {
        lock (_aliasGate)
        {
            if (_sourceIdByAlias.Remove(sourceId, out var owner))
            {
                _aliasBySourceId.Remove(owner);
            }

            _knownLogicalSources[sourceId] = resolution;
            if (alias is null)
            {
                return;
            }

            var hasOldAlias = _aliasBySourceId.TryGetValue(sourceId, out var oldAlias);
            if (hasOldAlias && oldAlias == alias)
            {
                _knownLogicalSources[alias] = resolution;
                return;
            }

            if (alias == sourceId || (_knownLogicalSources.ContainsKey(alias) && !_sourceIdByAlias.ContainsKey(alias)))
            {
                DropAliasOf(sourceId);
                return;
            }

            if (_sourceIdByAlias.TryGetValue(alias, out var previousOwner))
            {
                _aliasBySourceId.Remove(previousOwner);
            }

            _aliasBySourceId[sourceId] = alias;
            _sourceIdByAlias[alias] = sourceId;
            _knownLogicalSources[alias] = resolution;
            if (hasOldAlias)
            {
                _sourceIdByAlias.Remove(oldAlias!);
                _knownLogicalSources.TryRemove(oldAlias!, out _);
            }
        }
    }

    private void CacheRehomedSource(PluginDeviceRuntimeResolution resolution)
    {
        string? alias;
        lock (_aliasGate)
        {
            _aliasBySourceId.TryGetValue(resolution.ExternalId, out alias);
        }

        CacheLogicalSource(resolution.ExternalId, resolution, alias);
    }

    private void ForgetLogicalSource(string key)
    {
        lock (_aliasGate)
        {
            if (_sourceIdByAlias.Remove(key, out var owner))
            {
                _aliasBySourceId.Remove(owner);
                _knownLogicalSources.TryRemove(owner, out _);
            }

            DropAliasOf(key);
            _knownLogicalSources.TryRemove(key, out _);
        }
    }

    private string CanonicalSourceKey(string sourceIdentifier)
    {
        var key = sourceIdentifier.Trim();
        lock (_aliasGate)
        {
            return _sourceIdByAlias.TryGetValue(key, out var owner) ? owner.Trim() : key;
        }
    }

    private bool PredatesOfflineReport(string sourceIdentifier, DateTimeOffset capturedAtUtc) =>
        !_offlineSince.IsEmpty && _offlineSince.TryGetValue(CanonicalSourceKey(sourceIdentifier), out var offlineAt) && capturedAtUtc < offlineAt;

    private Task StopMotionRepeaterAsync(string sourceIdentifier) => _motionRepeaters.StopAsync(CanonicalSourceKey(sourceIdentifier));

    private void InvalidateLogicalSourceOwner(string key)
    {
        lock (_aliasGate)
        {
            _knownLogicalSources.TryRemove(key, out _);
            if (_sourceIdByAlias.TryGetValue(key, out var sourceId))
            {
                _knownLogicalSources.TryRemove(sourceId, out _);
                return;
            }

            if (_aliasBySourceId.TryGetValue(key, out var alias))
            {
                _knownLogicalSources.TryRemove(alias, out _);
            }
        }
    }

    private void DropAliasOf(string sourceId)
    {
        if (_aliasBySourceId.Remove(sourceId, out var alias))
        {
            _sourceIdByAlias.Remove(alias);
            _knownLogicalSources.TryRemove(alias, out _);
        }
    }

    private static string NormalizeSourceUniqueKey(string? sourceTopic, string sourceId)
    {
        return string.IsNullOrWhiteSpace(sourceTopic) ? sourceId.Trim() : sourceTopic.Trim();
    }

    internal ITelemetryLastValueStore ResolveTelemetryLastValueStore(IServiceProvider services) =>
        _telemetryLastValueStore ??= services.GetRequiredService<ITelemetryLastValueStore>();

    internal Task<TelemetryAppendPlan> PlanTelemetryBatchAsync(
        IServiceProvider services,
        IReadOnlyList<TelemetryReading> readings,
        IReadOnlySet<(Guid LogicalDeviceId, string MetricName)> deltaUsageSeries,
        CancellationToken cancellationToken) =>
        TelemetryAppendPlanner.PlanAsync(
            readings,
            ResolveTelemetryLastValueStore(services),
            _streamPredecessors,
            deltaUsageSeries,
            telemetryIngest,
            cancellationToken);

    private void WarnIfTextShortened(TelemetryReading reading)
    {
        if (reading.TextValue is { Length: > TelemetrySample.MaxTextValueLength } value)
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: device source {DeviceSourceId} reported {MetricName} as {Length} characters, longer than the {Max} the telemetry column holds; the value was truncated so the sample and its batch neighbours could be written.",
                instanceId, reading.Series.DeviceSourceId, reading.Series.MetricName, value.Length, TelemetrySample.MaxTextValueLength);
        }
    }

    private static void CollectCanonicalTelemetry(
        List<TelemetryReading> readings,
        Guid logicalDeviceId,
        Guid deviceSourceId,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalStateMap,
        CapabilityAvailabilityDescriptor? descriptor,
        CanonicalDeviceType deviceType,
        DateTimeOffset? sourceObservedAtUtc,
        DateTimeOffset capturedAtUtc,
        IReadOnlySet<string>? reportedKeys)
    {
        var descriptorUnits = descriptor?.Capabilities
            .Where(c => c.Kind == CapabilityKind.Number && c.Unit is not null)
            .GroupBy(c => c.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Unit, StringComparer.Ordinal);

        CatalogNumberUnits.TryGetValue(deviceType, out var catalogUnits);

        foreach (var (key, value) in canonicalStateMap)
        {
            if (value is not { Kind: CapabilityKind.Number, Number: { } numericValue })
            {
                continue;
            }

            string? unit = null;
            if (descriptorUnits is not null && descriptorUnits.TryGetValue(key, out var descriptorUnit))
            {
                unit = descriptorUnit;
            }
            else if (catalogUnits is not null && catalogUnits.TryGetValue(key, out var catalogUnit))
            {
                unit = catalogUnit;
            }

            readings.Add(new TelemetryReading(
                new TelemetrySeriesKey(deviceSourceId, key),
                logicalDeviceId,
                TelemetryValueKind.Number,
                numericValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
                numericValue,
                null,
                null,
                unit,
                capturedAtUtc,
                sourceObservedAtUtc,
                reportedKeys?.Contains(key) == true));
        }
    }

    private static readonly FrozenDictionary<CanonicalDeviceType, FrozenDictionary<string, string>> CatalogNumberUnits =
        CanonicalCapabilityCatalog.All.ToFrozenDictionary(
            entry => entry.Key,
            entry => entry.Value
                .Where(e => e.Kind == CapabilityKind.Number && e.Unit is not null)
                .GroupBy(e => e.Key, StringComparer.Ordinal)
                .ToFrozenDictionary(g => g.Key, g => g.First().Unit!, StringComparer.Ordinal));

    private static Dictionary<string, MetricValue> ExtractScalarValues(JsonElement? element)
    {
        var result = new Dictionary<string, MetricValue>(StringComparer.OrdinalIgnoreCase);

        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var property in element.Value.EnumerateObject())
        {
            var name = NormalizeMetricName(property.Name);
            var unit = MetricUnits.TryGetValue(name, out var knownUnit) ? knownUnit : null;
            var metric = NormalizeMetricValue(name, property.Value, unit);
            if (metric is not null)
            {
                result[name] = metric;
            }
        }

        return result;
    }

    private static MetricValue? NormalizeMetricValue(string name, JsonElement value, string? unit)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var numeric) =>
                new MetricValue(name, numeric, null, null, unit, numeric.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            JsonValueKind.String when value.GetString() is { } s && !string.IsNullOrWhiteSpace(s) =>
                new MetricValue(name, null, s.Trim(), null, unit, s.Trim()),
            JsonValueKind.True => new MetricValue(name, null, null, true, unit, "true"),
            JsonValueKind.False => new MetricValue(name, null, null, false, unit, "false"),
            _ => null
        };
    }

    private static string NormalizeMetricName(string name) =>
        name.Trim().ToLowerInvariant().Replace(' ', '_');

    private static string BuildDisplayName(string metricName) =>
        System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(metricName.Replace('_', ' '));

    internal static string ComputeFreshness(DeviceAvailability availability, DateTimeOffset now, DateTimeOffset? observedAtUtc, TimeSpan labelTtl)
        => DeviceFreshnessLabel.Compute(availability, observedAtUtc, now, labelTtl);

    internal static string ComputeStatePushFreshness(
        DeviceAvailability availability, DateTimeOffset now, DateTimeOffset? sourceObservedAtUtc, TimeSpan labelTtl, TimeSpan sourceTimeWindow)
        => ComputeFreshness(availability, now, TelemetrySampleIdentity.NotAheadOfCapture(sourceObservedAtUtc, now, sourceTimeWindow) ?? now, labelTtl);

    private sealed record MetricValue(
        string MetricName,
        double? NumericValue,
        string? TextValue,
        bool? BoolValue,
        string? Unit,
        string ComparableValue);

    private sealed class NoOpOwnershipIndex : IPluginDeviceOwnershipIndex
    {
        public static readonly NoOpOwnershipIndex Instance = new();
        public bool TryGet(Guid pluginInstanceId, string externalId, out OwnedDevice owned) { owned = default; return false; }
        public bool TryGetByLogicalId(Guid logicalDeviceId, out OwnedDevice owned) { owned = default; return false; }
        public bool TryGetSource(Guid logicalDeviceId, string externalId, out OwnedDevice owned) { owned = default; return false; }
        public void Upsert(string externalId, OwnedDevice owned) { }
        public void Remove(Guid pluginInstanceId, string externalId) { }
    }

    private sealed record DeviceStateUpdate(
        string DeviceSourceId, string StateJson, DateTimeOffset CapturedAtUtc, CanonicalDevice? CanonicalState = null, DateTimeOffset? SourceObservedAtUtc = null, bool StateOnly = false);

    private sealed record QueuedStateUpdate(DeviceStateUpdate Update, long Sequence, long Bytes, bool StateOnly = false)
    {
        public int Reserved;
    }

    private readonly record struct FeedKey(bool Typed, string SourceId);

    private sealed record QueuedFeedPublish(FeedKey Key, Func<CancellationToken, Task> Action, long Bytes, long Sequence)
    {
        public int Reserved;
    }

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
            _ => CanonicalDeviceType.Unknown.ToString()
        };
    }

    internal static CapabilityAvailabilityDescriptor? BuildCapabilityDescriptor(TypedDiscoveredDevice device) =>
        BuildCapabilityDescriptor(device, droppedOptionMetadata: null);

    internal static CapabilityAvailabilityDescriptor? BuildCapabilityDescriptor(
        TypedDiscoveredDevice device, ICollection<string>? droppedOptionMetadata)
    {
        switch (device)
        {
            case DiscoveredLightDevice light:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Light)
                    .Toggle("light.isOn", light.State.IsControllable);
                if (light.Brightness != null) b.Number("light.brightness", light.Brightness.IsControllable, light.Brightness.MinValue, light.Brightness.MaxValue, light.Brightness.Step);
                if (light.ColorTemperature != null) b.Number("light.colorTemperature", light.ColorTemperature.IsControllable, light.ColorTemperature.MinValue, light.ColorTemperature.MaxValue, light.ColorTemperature.Step);
                if (light.Color != null) b.Color("light.color", light.Color.IsControllable);
                if (light.Effect != null) b.OpenEnum("light.effect", light.Effect.IsControllable, light.Effect.AllowedValues);
                if (light.Transition != null) b.Number("light.transition", light.Transition.IsControllable, light.Transition.MinValue, light.Transition.MaxValue, light.Transition.Step);
                if (light.ColorMode != null) b.OpenEnum("light.colorMode", light.ColorMode.IsControllable, light.ColorMode.AllowedValues);
                if (light.EffectSpeed != null) b.Number("light.effectSpeed", light.EffectSpeed.IsControllable, light.EffectSpeed.MinValue, light.EffectSpeed.MaxValue, light.EffectSpeed.Step);
                if (light.MusicMode != null) b.Toggle("light.musicMode", light.MusicMode.IsControllable);
                if (light.MusicEffect != null) b.OpenEnum("light.musicEffect", light.MusicEffect.IsControllable, light.MusicEffect.AllowedValues);
                return b.Build();
            }
            case DiscoveredSwitchDevice sw:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Switch);
                if (sw.Channels.Count > 0) b.Channels("switch.channels", sw.Channels.Any(c => c.IsControllable), ChannelDeclarationsFor(sw.Channels));
                if (sw.Backlight != null) b.Toggle("switch.backlight", sw.Backlight.IsControllable);
                if (sw.PowerOnBehavior != null) b.Enum("switch.powerOnBehavior", sw.PowerOnBehavior.IsControllable, NarrowedTokens(CanonicalDeviceType.Switch, "switch.powerOnBehavior", sw.PowerOnBehavior));
                if (sw.ChildLock != null) b.Enum("switch.childLock", sw.ChildLock.IsControllable, NarrowedTokens(CanonicalDeviceType.Switch, "switch.childLock", sw.ChildLock));
                if (sw.IndicatorMode != null) b.OpenEnum("switch.indicatorMode", sw.IndicatorMode.IsControllable, sw.IndicatorMode.AllowedValues);
                return b.Build();
            }
            case DiscoveredOutletDevice outlet:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Outlet);
                if (outlet.Channels.Count > 0) b.Channels("outlet.channels", outlet.Channels.Any(c => c.IsControllable), ChannelDeclarationsFor(outlet.Channels));
                if (outlet.PowerWatts != null) b.Number("outlet.power.power", outlet.PowerWatts.IsControllable, outlet.PowerWatts.MinValue, outlet.PowerWatts.MaxValue, outlet.PowerWatts.Step);
                if (outlet.EnergyKWh != null) b.Number("outlet.power.energy", outlet.EnergyKWh.IsControllable, outlet.EnergyKWh.MinValue, outlet.EnergyKWh.MaxValue, outlet.EnergyKWh.Step);
                if (outlet.VoltageVolts != null) b.Number("outlet.power.voltage", outlet.VoltageVolts.IsControllable, outlet.VoltageVolts.MinValue, outlet.VoltageVolts.MaxValue, outlet.VoltageVolts.Step);
                if (outlet.CurrentAmperes != null) b.Number("outlet.power.current", outlet.CurrentAmperes.IsControllable, outlet.CurrentAmperes.MinValue, outlet.CurrentAmperes.MaxValue, outlet.CurrentAmperes.Step);
                if (outlet.Backlight != null) b.Toggle("outlet.backlight", outlet.Backlight.IsControllable);
                if (outlet.PowerOnBehavior != null) b.Enum("outlet.powerOnBehavior", outlet.PowerOnBehavior.IsControllable, NarrowedTokens(CanonicalDeviceType.Outlet, "outlet.powerOnBehavior", outlet.PowerOnBehavior));
                if (outlet.ChildLock != null) b.Enum("outlet.childLock", outlet.ChildLock.IsControllable, NarrowedTokens(CanonicalDeviceType.Outlet, "outlet.childLock", outlet.ChildLock));
                if (outlet.IndicatorMode != null) b.OpenEnum("outlet.indicatorMode", outlet.IndicatorMode.IsControllable, outlet.IndicatorMode.AllowedValues);
                return b.Build();
            }
            case DiscoveredSensorDevice sensor:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Sensor);
                if (sensor.Temperature != null) b.Number("sensor.temperature", sensor.Temperature.IsControllable, sensor.Temperature.MinValue, sensor.Temperature.MaxValue, sensor.Temperature.Step);
                if (sensor.Humidity != null) b.Number("sensor.humidity", sensor.Humidity.IsControllable, sensor.Humidity.MinValue, sensor.Humidity.MaxValue, sensor.Humidity.Step);
                if (sensor.Illuminance != null) b.Number("sensor.illuminance", sensor.Illuminance.IsControllable, sensor.Illuminance.MinValue, sensor.Illuminance.MaxValue, sensor.Illuminance.Step);
                if (sensor.MotionDetected != null) b.Toggle("sensor.motionDetected", sensor.MotionDetected.IsControllable);
                if (sensor.BatteryLow != null) b.Toggle("sensor.batteryLow", sensor.BatteryLow.IsControllable);
                if (sensor.BatteryLevel != null) b.Number("sensor.batteryLevel", sensor.BatteryLevel.IsControllable, sensor.BatteryLevel.MinValue, sensor.BatteryLevel.MaxValue, sensor.BatteryLevel.Step);
                if (sensor.ContactOpen != null) b.Toggle("sensor.contactOpen", sensor.ContactOpen.IsControllable);
                if (sensor.Co2 != null) b.Number("sensor.co2", sensor.Co2.IsControllable, sensor.Co2.MinValue, sensor.Co2.MaxValue, sensor.Co2.Step);
                if (sensor.Voc != null) b.Number("sensor.voc", sensor.Voc.IsControllable, sensor.Voc.MinValue, sensor.Voc.MaxValue, sensor.Voc.Step);
                if (sensor.Pm1 != null) b.Number("sensor.pm1", sensor.Pm1.IsControllable, sensor.Pm1.MinValue, sensor.Pm1.MaxValue, sensor.Pm1.Step);
                if (sensor.Pm25 != null) b.Number("sensor.pm25", sensor.Pm25.IsControllable, sensor.Pm25.MinValue, sensor.Pm25.MaxValue, sensor.Pm25.Step);
                if (sensor.Pm10 != null) b.Number("sensor.pm10", sensor.Pm10.IsControllable, sensor.Pm10.MinValue, sensor.Pm10.MaxValue, sensor.Pm10.Step);
                if (sensor.Formaldehyde != null) b.Number("sensor.formaldehyde", sensor.Formaldehyde.IsControllable, sensor.Formaldehyde.MinValue, sensor.Formaldehyde.MaxValue, sensor.Formaldehyde.Step);
                if (sensor.AirQualityIndex != null) b.Number("sensor.airQualityIndex", sensor.AirQualityIndex.IsControllable, sensor.AirQualityIndex.MinValue, sensor.AirQualityIndex.MaxValue, sensor.AirQualityIndex.Step);
                if (sensor.SoilMoisture != null) b.Number("sensor.soilMoisture", sensor.SoilMoisture.IsControllable, sensor.SoilMoisture.MinValue, sensor.SoilMoisture.MaxValue, sensor.SoilMoisture.Step);
                if (sensor.Noise != null) b.Number("sensor.noise", sensor.Noise.IsControllable, sensor.Noise.MinValue, sensor.Noise.MaxValue, sensor.Noise.Step);
                if (sensor.UvIndex != null) b.Number("sensor.uvIndex", sensor.UvIndex.IsControllable, sensor.UvIndex.MinValue, sensor.UvIndex.MaxValue, sensor.UvIndex.Step);
                if (sensor.Power != null) b.Number("sensor.power", sensor.Power.IsControllable, sensor.Power.MinValue, sensor.Power.MaxValue, sensor.Power.Step);
                if (sensor.Energy != null) b.Number("sensor.energy", sensor.Energy.IsControllable, sensor.Energy.MinValue, sensor.Energy.MaxValue, sensor.Energy.Step);
                if (sensor.Voltage != null) b.Number("sensor.voltage", sensor.Voltage.IsControllable, sensor.Voltage.MinValue, sensor.Voltage.MaxValue, sensor.Voltage.Step);
                if (sensor.Current != null) b.Number("sensor.current", sensor.Current.IsControllable, sensor.Current.MinValue, sensor.Current.MaxValue, sensor.Current.Step);
                if (sensor.OccupancyDetected != null) b.Toggle("sensor.occupancyDetected", sensor.OccupancyDetected.IsControllable);
                if (sensor.PresenceDetected != null) b.Toggle("sensor.presenceDetected", sensor.PresenceDetected.IsControllable);
                if (sensor.LeakDetected != null) b.Toggle("sensor.leakDetected", sensor.LeakDetected.IsControllable);
                if (sensor.VibrationDetected != null) b.Toggle("sensor.vibrationDetected", sensor.VibrationDetected.IsControllable);
                if (sensor.TamperDetected != null) b.Toggle("sensor.tamperDetected", sensor.TamperDetected.IsControllable);
                if (sensor.GasDetected != null) b.Toggle("sensor.gasDetected", sensor.GasDetected.IsControllable);
                if (sensor.Pressure != null) b.Number("sensor.pressure", sensor.Pressure.IsControllable, sensor.Pressure.MinValue, sensor.Pressure.MaxValue, sensor.Pressure.Step);
                if (sensor.LinkQuality != null) b.Number("sensor.linkQuality", sensor.LinkQuality.IsControllable, sensor.LinkQuality.MinValue, sensor.LinkQuality.MaxValue, sensor.LinkQuality.Step);
                if (sensor.Flow != null) b.Number("sensor.flow", sensor.Flow.IsControllable, sensor.Flow.MinValue, sensor.Flow.MaxValue, sensor.Flow.Step);
                if (sensor.CarbonMonoxide != null) b.Number("sensor.carbonMonoxide", sensor.CarbonMonoxide.IsControllable, sensor.CarbonMonoxide.MinValue, sensor.CarbonMonoxide.MaxValue, sensor.CarbonMonoxide.Step);
                if (sensor.NitrogenDioxide != null) b.Number("sensor.nitrogenDioxide", sensor.NitrogenDioxide.IsControllable, sensor.NitrogenDioxide.MinValue, sensor.NitrogenDioxide.MaxValue, sensor.NitrogenDioxide.Step);
                if (sensor.Ozone != null) b.Number("sensor.ozone", sensor.Ozone.IsControllable, sensor.Ozone.MinValue, sensor.Ozone.MaxValue, sensor.Ozone.Step);
                if (sensor.Radon != null) b.Number("sensor.radon", sensor.Radon.IsControllable, sensor.Radon.MinValue, sensor.Radon.MaxValue, sensor.Radon.Step);
                return b.Build();
            }
            case DiscoveredClimateDevice climate:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Climate);
                if (climate.CurrentTemperature != null) b.Number("climate.currentTemperature", climate.CurrentTemperature.IsControllable, climate.CurrentTemperature.MinValue, climate.CurrentTemperature.MaxValue, climate.CurrentTemperature.Step);
                if (climate.TargetTemperature != null) b.Number("climate.targetTemperature", climate.TargetTemperature.IsControllable, climate.TargetTemperature.MinValue, climate.TargetTemperature.MaxValue, climate.TargetTemperature.Step);
                if (climate.Mode != null) b.Enum("climate.mode", climate.Mode.IsControllable, NarrowedTokens(CanonicalDeviceType.Climate, "climate.mode", climate.Mode));
                if (climate.RunningState != null) b.Enum("climate.runningState", climate.RunningState.IsControllable, NarrowedTokens(CanonicalDeviceType.Climate, "climate.runningState", climate.RunningState));
                if (climate.LocalTemperatureCalibration != null) b.Number("climate.localTemperatureCalibration", climate.LocalTemperatureCalibration.IsControllable, climate.LocalTemperatureCalibration.MinValue, climate.LocalTemperatureCalibration.MaxValue, climate.LocalTemperatureCalibration.Step);
                if (climate.Preset != null) b.Enum("climate.preset", climate.Preset.IsControllable, NarrowedTokens(CanonicalDeviceType.Climate, "climate.preset", climate.Preset));
                if (climate.Position != null) b.Number("climate.position", climate.Position.IsControllable, climate.Position.MinValue, climate.Position.MaxValue, climate.Position.Step);
                if (climate.BatteryLow != null) b.Toggle("climate.batteryLow", climate.BatteryLow.IsControllable);
                if (climate.BatteryLevel != null) b.Number("climate.batteryLevel", climate.BatteryLevel.IsControllable, climate.BatteryLevel.MinValue, climate.BatteryLevel.MaxValue, climate.BatteryLevel.Step);
                if (climate.WorkdaysSchedule != null) b.Text("climate.workdaysSchedule", climate.WorkdaysSchedule.IsControllable);
                if (climate.HolidaysSchedule != null) b.Text("climate.holidaysSchedule", climate.HolidaysSchedule.IsControllable);
                if (climate.ChildLock != null) b.Enum("climate.childLock", climate.ChildLock.IsControllable, NarrowedTokens(CanonicalDeviceType.Climate, "climate.childLock", climate.ChildLock));
                if (climate.AwayMode != null) b.Enum("climate.awayMode", climate.AwayMode.IsControllable, NarrowedTokens(CanonicalDeviceType.Climate, "climate.awayMode", climate.AwayMode));
                if (climate.AutoLock != null) b.Enum("climate.autoLock", climate.AutoLock.IsControllable, NarrowedTokens(CanonicalDeviceType.Climate, "climate.autoLock", climate.AutoLock));
                if (climate.WindowDetection != null) b.Enum("climate.windowDetection", climate.WindowDetection.IsControllable, NarrowedTokens(CanonicalDeviceType.Climate, "climate.windowDetection", climate.WindowDetection));
                if (climate.EcoTemperature != null) b.Number("climate.ecoTemperature", climate.EcoTemperature.IsControllable, climate.EcoTemperature.MinValue, climate.EcoTemperature.MaxValue, climate.EcoTemperature.Step);
                if (climate.ComfortTemperature != null) b.Number("climate.comfortTemperature", climate.ComfortTemperature.IsControllable, climate.ComfortTemperature.MinValue, climate.ComfortTemperature.MaxValue, climate.ComfortTemperature.Step);
                if (climate.AwayPresetTemperature != null) b.Number("climate.awayPresetTemperature", climate.AwayPresetTemperature.IsControllable, climate.AwayPresetTemperature.MinValue, climate.AwayPresetTemperature.MaxValue, climate.AwayPresetTemperature.Step);
                if (climate.BoostTime != null) b.Number("climate.boostTime", climate.BoostTime.IsControllable, climate.BoostTime.MinValue, climate.BoostTime.MaxValue, climate.BoostTime.Step);
                if (climate.AwayPresetDays != null) b.Number("climate.awayPresetDays", climate.AwayPresetDays.IsControllable, climate.AwayPresetDays.MinValue, climate.AwayPresetDays.MaxValue, climate.AwayPresetDays.Step);
                if (climate.Week != null) b.Enum("climate.week", climate.Week.IsControllable, NarrowedTokens(CanonicalDeviceType.Climate, "climate.week", climate.Week));
                if (climate.HeatingSetpoint != null) b.Number("climate.heatingSetpoint", climate.HeatingSetpoint.IsControllable, climate.HeatingSetpoint.MinValue, climate.HeatingSetpoint.MaxValue, climate.HeatingSetpoint.Step);
                if (climate.CoolingSetpoint != null) b.Number("climate.coolingSetpoint", climate.CoolingSetpoint.IsControllable, climate.CoolingSetpoint.MinValue, climate.CoolingSetpoint.MaxValue, climate.CoolingSetpoint.Step);
                if (climate.CurrentHumidity != null) b.Number("climate.currentHumidity", climate.CurrentHumidity.IsControllable, climate.CurrentHumidity.MinValue, climate.CurrentHumidity.MaxValue, climate.CurrentHumidity.Step);
                if (climate.TargetHumidity != null) b.Number("climate.targetHumidity", climate.TargetHumidity.IsControllable, climate.TargetHumidity.MinValue, climate.TargetHumidity.MaxValue, climate.TargetHumidity.Step);
                if (climate.FanMode != null) b.Enum("climate.fanMode", climate.FanMode.IsControllable, NarrowedTokens(CanonicalDeviceType.Climate, "climate.fanMode", climate.FanMode));
                if (climate.SwingMode != null) b.Enum("climate.swingMode", climate.SwingMode.IsControllable, NarrowedTokens(CanonicalDeviceType.Climate, "climate.swingMode", climate.SwingMode));
                if (climate.SwingHorizontalMode != null) b.Enum("climate.swingHorizontalMode", climate.SwingHorizontalMode.IsControllable, NarrowedTokens(CanonicalDeviceType.Climate, "climate.swingHorizontalMode", climate.SwingHorizontalMode));
                return b.Build();
            }
            case DiscoveredCoverDevice cover:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Cover)
                    .Number("cover.position", cover.Position.IsControllable, cover.Position.MinValue, cover.Position.MaxValue, cover.Position.Step);
                if (cover.StateControl != null) b.Enum("cover.state", cover.StateControl.IsControllable, NarrowedTokens(CanonicalDeviceType.Cover, "cover.state", cover.StateControl));
                if (cover.Moving != null) b.Toggle("cover.moving", cover.Moving.IsControllable);
                if (cover.TiltAngle != null) b.Number("cover.tiltAngle", cover.TiltAngle.IsControllable, cover.TiltAngle.MinValue, cover.TiltAngle.MaxValue, cover.TiltAngle.Step);
                if (cover.BatteryLow != null) b.Toggle("cover.batteryLow", cover.BatteryLow.IsControllable);
                if (cover.TiltPercent != null) b.Number("cover.tiltPercent", cover.TiltPercent.IsControllable, cover.TiltPercent.MinValue, cover.TiltPercent.MaxValue, cover.TiltPercent.Step);
                if (cover.DeviceClass != null) b.Enum("cover.deviceClass", false , NarrowedTokens(CanonicalDeviceType.Cover, "cover.deviceClass", cover.DeviceClass));
                return b.Build();
            }
            case DiscoveredLockDevice lockDev:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Lock)
                    .Enum("lock.lockState", lockDev.LockState.IsControllable, NarrowedTokens(CanonicalDeviceType.Lock, "lock.lockState", lockDev.LockState));
                if (lockDev.BatteryLevel != null) b.Number("lock.batteryLevel", lockDev.BatteryLevel.IsControllable, lockDev.BatteryLevel.MinValue, lockDev.BatteryLevel.MaxValue, lockDev.BatteryLevel.Step);
                if (lockDev.BatteryLow != null) b.Toggle("lock.batteryLow", lockDev.BatteryLow.IsControllable);
                if (lockDev.DoorState != null) b.Enum("lock.doorState", false , NarrowedTokens(CanonicalDeviceType.Lock, "lock.doorState", lockDev.DoorState));
                if (lockDev.ChangedBy != null) b.Text("lock.changedBy", false );
                return b.Build();
            }
            case DiscoveredFanDevice fan:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Fan)
                    .Toggle("fan.isOn", fan.State.IsControllable);
                if (fan.FanMode is { } fanMode)
                    b.Enum("fan.fanMode", fanMode.IsControllable, NarrowedTokens(CanonicalDeviceType.Fan, "fan.fanMode", fanMode));
                if (fan.Oscillating != null) b.Toggle("fan.oscillating", fan.Oscillating.IsControllable);
                if (fan.BatteryLow != null) b.Toggle("fan.batteryLow", fan.BatteryLow.IsControllable);
                if (fan.SpeedPercent != null) b.Number("fan.percent", fan.SpeedPercent.IsControllable, fan.SpeedPercent.MinValue, fan.SpeedPercent.MaxValue, fan.SpeedPercent.Step);
                if (fan.PresetMode != null) b.OpenEnum("fan.presetMode", fan.PresetMode.IsControllable, fan.PresetMode.AllowedValues);
                if (fan.Direction != null) b.Enum("fan.direction", fan.Direction.IsControllable, NarrowedTokens(CanonicalDeviceType.Fan, "fan.direction", fan.Direction));
                return b.Build();
            }
            case DiscoveredSmokeCoDetectorDevice detector:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.SmokeCoDetector);
                if (detector.Smoke != null) b.Toggle("smokecodetector.smokeDetected", detector.Smoke.IsControllable);
                if (detector.CarbonMonoxide != null) b.Toggle("smokecodetector.coDetected", detector.CarbonMonoxide.IsControllable);
                if (detector.CoPpm != null) b.Number("smokecodetector.coPpm", detector.CoPpm.IsControllable, detector.CoPpm.MinValue, detector.CoPpm.MaxValue, detector.CoPpm.Step);
                if (detector.TestMode != null) b.Toggle("smokecodetector.testMode", detector.TestMode.IsControllable);
                if (detector.BatteryLevel != null) b.Number("smokecodetector.batteryLevel", detector.BatteryLevel.IsControllable, detector.BatteryLevel.MinValue, detector.BatteryLevel.MaxValue, detector.BatteryLevel.Step);
                if (detector.BatteryLow != null) b.Toggle("smokecodetector.batteryLow", detector.BatteryLow.IsControllable);
                if (detector.EndOfLife != null) b.Toggle("smokecodetector.endOfLife", detector.EndOfLife.IsControllable);
                if (detector.FaultDetected != null) b.Toggle("smokecodetector.faultDetected", detector.FaultDetected.IsControllable);
                if (detector.Muted != null) b.Toggle("smokecodetector.muted", detector.Muted.IsControllable);
                if (detector.Sensitivity != null) b.Enum("smokecodetector.sensitivity", detector.Sensitivity.IsControllable, NarrowedTokens(CanonicalDeviceType.SmokeCoDetector, "smokecodetector.sensitivity", detector.Sensitivity));
                if (detector.AlarmState != null) b.Enum("smokecodetector.alarmState", detector.AlarmState.IsControllable, NarrowedTokens(CanonicalDeviceType.SmokeCoDetector, "smokecodetector.alarmState", detector.AlarmState));
                return b.Build();
            }
            case DiscoveredGasDetectorDevice gas:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.GasDetector);
                if (gas.GasDetected != null) b.Toggle("gasdetector.gasDetected", gas.GasDetected.IsControllable);
                if (gas.GasConcentration != null) b.Number("gasdetector.gasConcentration", gas.GasConcentration.IsControllable, gas.GasConcentration.MinValue, gas.GasConcentration.MaxValue, gas.GasConcentration.Step);
                if (gas.TestMode != null) b.Toggle("gasdetector.testMode", gas.TestMode.IsControllable);
                if (gas.BatteryLevel != null) b.Number("gasdetector.batteryLevel", gas.BatteryLevel.IsControllable, gas.BatteryLevel.MinValue, gas.BatteryLevel.MaxValue, gas.BatteryLevel.Step);
                if (gas.BatteryLow != null) b.Toggle("gasdetector.batteryLow", gas.BatteryLow.IsControllable);
                if (gas.EndOfLife != null) b.Toggle("gasdetector.endOfLife", gas.EndOfLife.IsControllable);
                if (gas.FaultDetected != null) b.Toggle("gasdetector.faultDetected", gas.FaultDetected.IsControllable);
                if (gas.Muted != null) b.Toggle("gasdetector.muted", gas.Muted.IsControllable);
                if (gas.Sensitivity != null) b.Enum("gasdetector.sensitivity", gas.Sensitivity.IsControllable, NarrowedTokens(CanonicalDeviceType.GasDetector, "gasdetector.sensitivity", gas.Sensitivity));
                if (gas.AlarmState != null) b.Enum("gasdetector.alarmState", gas.AlarmState.IsControllable, NarrowedTokens(CanonicalDeviceType.GasDetector, "gasdetector.alarmState", gas.AlarmState));
                return b.Build();
            }
            case DiscoveredValveDevice valve:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Valve)
                    .Toggle("valve.isOpen", valve.IsOpen.IsControllable);
                if (valve.State != null) b.Enum("valve.state", valve.State.IsControllable, NarrowedTokens(CanonicalDeviceType.Valve, "valve.state", valve.State));
                if (valve.Position != null) b.Number("valve.position", valve.Position.IsControllable, valve.Position.MinValue, valve.Position.MaxValue, valve.Position.Step);
                if (valve.BatteryLow != null) b.Toggle("valve.batteryLow", valve.BatteryLow.IsControllable);
                return b.Build();
            }
            case DiscoveredSirenDevice siren:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Siren)
                    .Toggle("siren.isOn", siren.IsOn.IsControllable);
                if (siren.Tone != null) b.OpenEnum("siren.tone", siren.Tone.IsControllable, siren.Tone.AllowedValues);
                if (siren.Volume != null) b.Number("siren.volume", siren.Volume.IsControllable, siren.Volume.MinValue, siren.Volume.MaxValue, siren.Volume.Step);
                if (siren.Duration != null) b.Number("siren.duration", siren.Duration.IsControllable, siren.Duration.MinValue, siren.Duration.MaxValue, siren.Duration.Step);
                if (siren.Strobe != null) b.Toggle("siren.strobe", siren.Strobe.IsControllable);
                return b.Build();
            }
            case DiscoveredHumidifierDevice humidifier:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Humidifier)
                    .Toggle("humidifier.isOn", humidifier.IsOn.IsControllable);
                if (humidifier.CurrentHumidity != null) b.Number("humidifier.currentHumidity", humidifier.CurrentHumidity.IsControllable, humidifier.CurrentHumidity.MinValue, humidifier.CurrentHumidity.MaxValue, humidifier.CurrentHumidity.Step);
                if (humidifier.TargetHumidity != null) b.Number("humidifier.targetHumidity", humidifier.TargetHumidity.IsControllable, humidifier.TargetHumidity.MinValue, humidifier.TargetHumidity.MaxValue, humidifier.TargetHumidity.Step);
                if (humidifier.Mode != null) b.OpenEnum("humidifier.mode", humidifier.Mode.IsControllable, humidifier.Mode.AllowedValues);
                if (humidifier.DeviceClass != null) b.Enum("humidifier.deviceClass", false, NarrowedTokens(CanonicalDeviceType.Humidifier, "humidifier.deviceClass", humidifier.DeviceClass));
                if (humidifier.BatteryLow != null) b.Toggle("humidifier.batteryLow", humidifier.BatteryLow.IsControllable);
                return b.Build();
            }
            case DiscoveredWaterHeaterDevice waterHeater:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.WaterHeater)
                    .Toggle("waterheater.isOn", waterHeater.IsOn.IsControllable);
                if (waterHeater.CurrentTemperature != null) b.Number("waterheater.currentTemperature", waterHeater.CurrentTemperature.IsControllable, waterHeater.CurrentTemperature.MinValue, waterHeater.CurrentTemperature.MaxValue, waterHeater.CurrentTemperature.Step);
                if (waterHeater.TargetTemperature != null) b.Number("waterheater.targetTemperature", waterHeater.TargetTemperature.IsControllable, waterHeater.TargetTemperature.MinValue, waterHeater.TargetTemperature.MaxValue, waterHeater.TargetTemperature.Step);
                if (waterHeater.Mode != null) b.OpenEnum("waterheater.mode", waterHeater.Mode.IsControllable, waterHeater.Mode.AllowedValues);
                if (waterHeater.AwayMode != null) b.Toggle("waterheater.awayMode", waterHeater.AwayMode.IsControllable);
                return b.Build();
            }
            case DiscoveredVacuumDevice vacuum:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Vacuum);
                if (vacuum.Activity != null) b.Enum("vacuum.activity", false , NarrowedTokens(CanonicalDeviceType.Vacuum, "vacuum.activity", vacuum.Activity));
                if (vacuum.Command != null) b.Enum("vacuum.command", vacuum.Command.IsControllable, NarrowedTokens(CanonicalDeviceType.Vacuum, "vacuum.command", vacuum.Command));
                if (vacuum.FanSpeed != null) b.OpenEnum("vacuum.fanSpeed", vacuum.FanSpeed.IsControllable, vacuum.FanSpeed.AllowedValues, vacuum.FanSpeed.Options);
                if (vacuum.BatteryLevel != null) b.Number("vacuum.batteryLevel", vacuum.BatteryLevel.IsControllable, vacuum.BatteryLevel.MinValue, vacuum.BatteryLevel.MaxValue, vacuum.BatteryLevel.Step);
                if (vacuum.SelectedAreas != null) b.TokenSet("vacuum.selectedAreas", vacuum.SelectedAreas.IsControllable, vacuum.SelectedAreas.AllowedValues, vacuum.SelectedAreas.Options);
                if (vacuum.CurrentArea != null) b.OpenEnum("vacuum.currentArea", false, vacuum.CurrentArea.AllowedValues, vacuum.CurrentArea.Options);
                foreach (var drop in b.DroppedOptionMetadata) droppedOptionMetadata?.Add(drop);
                return b.Build();
            }
            case DiscoveredMediaPlayerDevice media:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.MediaPlayer);
                if (media.State != null) b.Enum("mediaplayer.state", media.State.IsControllable, NarrowedTokens(CanonicalDeviceType.MediaPlayer, "mediaplayer.state", media.State));
                if (media.Volume != null) b.Number("mediaplayer.volume", media.Volume.IsControllable, media.Volume.MinValue, media.Volume.MaxValue, media.Volume.Step);
                if (media.IsMuted != null) b.Toggle("mediaplayer.isMuted", media.IsMuted.IsControllable);
                if (media.Source != null) b.OpenEnum("mediaplayer.source", media.Source.IsControllable, media.Source.AllowedValues);
                if (media.SoundMode != null) b.OpenEnum("mediaplayer.soundMode", media.SoundMode.IsControllable, media.SoundMode.AllowedValues);
                if (media.MediaTitle != null) b.Text("mediaplayer.mediaTitle", media.MediaTitle.IsControllable);
                if (media.MediaArtist != null) b.Text("mediaplayer.mediaArtist", media.MediaArtist.IsControllable);
                if (media.Command != null) b.Enum("mediaplayer.command", media.Command.IsControllable, NarrowedTokens(CanonicalDeviceType.MediaPlayer, "mediaplayer.command", media.Command));
                if (media.Position != null) b.Number("mediaplayer.position", media.Position.IsControllable, media.Position.MinValue, media.Position.MaxValue, media.Position.Step);
                if (media.Duration != null) b.Number("mediaplayer.duration", false, media.Duration.MinValue, media.Duration.MaxValue, media.Duration.Step);
                return b.Build();
            }
            case DiscoveredAlarmControlPanelDevice alarmPanel:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.AlarmControlPanel)
                    .Enum("alarmcontrolpanel.state", alarmPanel.State.IsControllable, NarrowedTokens(CanonicalDeviceType.AlarmControlPanel, "alarmcontrolpanel.state", alarmPanel.State));
                if (alarmPanel.BatteryLow != null) b.Toggle("alarmcontrolpanel.batteryLow", alarmPanel.BatteryLow.IsControllable);
                return b.Build();
            }
            case DiscoveredSceneControllerDevice sceneController:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.SceneController);
                if (sceneController.BatteryLevel != null) b.Number("scenecontroller.batteryLevel", sceneController.BatteryLevel.IsControllable, sceneController.BatteryLevel.MinValue, sceneController.BatteryLevel.MaxValue, sceneController.BatteryLevel.Step);
                if (sceneController.BatteryLow != null) b.Toggle("scenecontroller.batteryLow", sceneController.BatteryLow.IsControllable);
                if (sceneController.Channels is { Count: > 0 }) b.Channels("scenecontroller.channels", false , ChannelDeclarationsFor(sceneController.Channels));
                return b.Build();
            }
            case DiscoveredCameraDevice camera:
            {
                var b = CanonicalAvailability.For(CanonicalDeviceType.Camera);
                if (camera.StreamState != null) b.Enum("camera.streamState", camera.StreamState.IsControllable, NarrowedTokens(CanonicalDeviceType.Camera, "camera.streamState", camera.StreamState));
                if (camera.Motion != null) b.Toggle("camera.motion", camera.Motion.IsControllable);
                if (camera.MotionDetection != null) b.Toggle("camera.motionDetection", camera.MotionDetection.IsControllable);
                if (camera.MotionSensitivity != null) b.Number("camera.motionSensitivity", camera.MotionSensitivity.IsControllable, camera.MotionSensitivity.MinValue, camera.MotionSensitivity.MaxValue, camera.MotionSensitivity.Step);
                if (camera.PrivacyShutter != null) b.Toggle("camera.privacyShutter", camera.PrivacyShutter.IsControllable);
                if (camera.LivestreamPrivacy != null) b.Toggle("camera.livestreamPrivacy", camera.LivestreamPrivacy.IsControllable);
                if (camera.RecordingPrivacy != null) b.Toggle("camera.recordingPrivacy", camera.RecordingPrivacy.IsControllable);
                if (camera.Recording != null) b.Toggle("camera.recording", camera.Recording.IsControllable);
                if (camera.SnapshotRecording != null) b.Toggle("camera.snapshotRecording", camera.SnapshotRecording.IsControllable);
                if (camera.NightVision != null) b.Enum("camera.nightVision", camera.NightVision.IsControllable, NarrowedTokens(CanonicalDeviceType.Camera, "camera.nightVision", camera.NightVision));
                if (camera.NightVisionIllumination != null) b.Enum("camera.nightVisionIllumination", camera.NightVisionIllumination.IsControllable, NarrowedTokens(CanonicalDeviceType.Camera, "camera.nightVisionIllumination", camera.NightVisionIllumination));
                if (camera.HdrMode != null) b.Toggle("camera.hdrMode", camera.HdrMode.IsControllable);
                if (camera.ImageFlipHorizontal != null) b.Toggle("camera.imageFlipHorizontal", camera.ImageFlipHorizontal.IsControllable);
                if (camera.ImageFlipVertical != null) b.Toggle("camera.imageFlipVertical", camera.ImageFlipVertical.IsControllable);
                if (camera.ImageRotation != null) b.Number("camera.imageRotation", camera.ImageRotation.IsControllable, camera.ImageRotation.MinValue, camera.ImageRotation.MaxValue, camera.ImageRotation.Step);
                if (camera.FrameRate != null) b.Number("camera.frameRate", camera.FrameRate.IsControllable, camera.FrameRate.MinValue, camera.FrameRate.MaxValue, camera.FrameRate.Step);
                if (camera.Pan != null) b.Number("camera.pan", camera.Pan.IsControllable, camera.Pan.MinValue, camera.Pan.MaxValue, camera.Pan.Step);
                if (camera.Tilt != null) b.Number("camera.tilt", camera.Tilt.IsControllable, camera.Tilt.MinValue, camera.Tilt.MaxValue, camera.Tilt.Step);
                if (camera.Zoom != null) b.Number("camera.zoom", camera.Zoom.IsControllable, camera.Zoom.MinValue, camera.Zoom.MaxValue, camera.Zoom.Step);
                if (camera.PtzPreset != null) b.OpenEnum("camera.ptzPreset", camera.PtzPreset.IsControllable, camera.PtzPreset.AllowedValues);
                if (camera.PtzMoving != null) b.Toggle("camera.ptzMoving", camera.PtzMoving.IsControllable);
                if (camera.MicrophoneMuted != null) b.Toggle("camera.microphoneMuted", camera.MicrophoneMuted.IsControllable);
                if (camera.MicrophoneVolume != null) b.Number("camera.microphoneVolume", camera.MicrophoneVolume.IsControllable, camera.MicrophoneVolume.MinValue, camera.MicrophoneVolume.MaxValue, camera.MicrophoneVolume.Step);
                if (camera.MicrophoneAgc != null) b.Toggle("camera.microphoneAgc", camera.MicrophoneAgc.IsControllable);
                if (camera.SpeakerMuted != null) b.Toggle("camera.speakerMuted", camera.SpeakerMuted.IsControllable);
                if (camera.SpeakerVolume != null) b.Number("camera.speakerVolume", camera.SpeakerVolume.IsControllable, camera.SpeakerVolume.MinValue, camera.SpeakerVolume.MaxValue, camera.SpeakerVolume.Step);
                if (camera.TwoWayTalk != null) b.Enum("camera.twoWayTalk", camera.TwoWayTalk.IsControllable, NarrowedTokens(CanonicalDeviceType.Camera, "camera.twoWayTalk", camera.TwoWayTalk));
                if (camera.StatusLight != null) b.Toggle("camera.statusLight", camera.StatusLight.IsControllable);
                if (camera.StatusLightBrightness != null) b.Enum("camera.statusLightBrightness", camera.StatusLightBrightness.IsControllable, NarrowedTokens(CanonicalDeviceType.Camera, "camera.statusLightBrightness", camera.StatusLightBrightness));
                if (camera.ChimeEnabled != null) b.Toggle("camera.chimeEnabled", camera.ChimeEnabled.IsControllable);
                if (camera.ChimeSound != null) b.OpenEnum("camera.chimeSound", camera.ChimeSound.IsControllable, camera.ChimeSound.AllowedValues);
                return b.Build();
            }

            default:
                return null;
        }
    }

    private static IReadOnlyList<string> CanonicalTokens(CanonicalDeviceType deviceType, string key)
    {
        var entry = CanonicalCapabilityCatalog.All[deviceType].First(d => d.Key == key);
        return entry.AllowedTokens
            ?? throw new InvalidOperationException(
                $"Catalog Enum capability '{key}' ({deviceType}) has no token set — the catalog is malformed.");
    }

    private static IReadOnlyList<string> NarrowedTokens(
        CanonicalDeviceType deviceType, string key, DiscoveredEnumFeature feature)
    {
        var canonical = CanonicalTokens(deviceType, key);

        var reported = new HashSet<string>(feature.AllowedValues, StringComparer.Ordinal);
        var narrowed = canonical.Where(reported.Contains).ToArray();
        return narrowed.Length > 0 ? narrowed : canonical;
    }

    private static IEnumerable<ChannelDeclaration> ChannelDeclarationsFor(IReadOnlyCollection<DiscoveredSwitchChannel> channels) =>
        channels.Select(c => new ChannelDeclaration(c.Index, c.SourceId, c.Name, c.IsControllable));

    private static IEnumerable<ChannelDeclaration> ChannelDeclarationsFor(IReadOnlyCollection<DiscoveredSceneControllerChannel> channels) =>
        channels.Select(c => new ChannelDeclaration(c.Index, c.SourceId, c.Name, Controllable: false));

    private static readonly JsonSerializerOptions _metadataSerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal enum RawStateRead { Read, VendorPayloadDiscarded, Refused }

    internal static RawStateRead ReadRawState(string? stateJson, bool hasCanonicalState, out string? rawForDb, out JsonElement? stateElement)
    {
        rawForDb = null;
        stateElement = null;
        if (string.IsNullOrWhiteSpace(stateJson)) return RawStateRead.Read;
        try
        {
            stateElement = JsonElement.Parse(stateJson, new JsonDocumentOptions { MaxDepth = MaxDeviceStateJsonDepth });
        }
        catch (JsonException)
        {
            return hasCanonicalState ? RawStateRead.VendorPayloadDiscarded : RawStateRead.Refused;
        }
        if (hasCanonicalState && HasUnstorableEscape(stateJson))
        {
            stateElement = null;
            return RawStateRead.VendorPayloadDiscarded;
        }
        rawForDb = stateJson;
        return RawStateRead.Read;
    }

    internal static bool TryPrepareStateText(string? rawJson, CanonicalDevice? canonical, out string? typedStateJson, out string refusal)
    {
        typedStateJson = null;
        refusal = "";
        if (rawJson is not null && HasUnstorableEscape(rawJson))
        {
            refusal = "the raw state holds a NUL or a lone surrogate";
            return false;
        }
        if (canonical is null) return true;
        if (canonical.GetType().Assembly != typeof(CanonicalDevice).Assembly)
        {
            refusal = $"'{canonical.GetType().FullName}' is not a canonical device type of Reeve.Contracts";
            return false;
        }
        try
        {
            typedStateJson = JsonSerializer.Serialize(canonical, canonical.GetType(), _metadataSerializerOptions);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            refusal = ex.Message;
            return false;
        }
        if (!HasUnstorableEscape(typedStateJson))
            return true;
        typedStateJson = null;
        refusal = "the typed state holds a NUL or a lone surrogate";
        return false;
    }

    private static bool HasUnstorableEscape(string json)
    {
        for (var i = 0; i < json.Length; i++)
        {
            if (json[i] != '\\') continue;
            if (!TryReadUnicodeEscape(json, i, out var code)) { i++; continue; }
            if (code == 0 || char.IsLowSurrogate((char)code)) return true;
            i += 5;
            if (!char.IsHighSurrogate((char)code)) continue;
            if (!TryReadUnicodeEscape(json, i + 1, out var low) || !char.IsLowSurrogate((char)low)) return true;
            i += 6;
        }
        return false;
    }

    private static bool TryReadUnicodeEscape(string json, int at, out int code)
    {
        code = 0;
        return at + 6 <= json.Length && json[at] == '\\' && json[at + 1] == 'u'
            && int.TryParse(json.AsSpan(at + 2, 4), System.Globalization.NumberStyles.AllowHexSpecifier, null, out code);
    }

    internal static CapabilityAvailabilityDescriptor? DeserializeDescriptorForPush(JsonDocument? descriptorJson) =>
        Reeve.Infrastructure.Devices.DeviceProjection.DeserializeAvailabilityDescriptor(descriptorJson);


    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: device event {EventType} from {SourceId}.")]
    private static partial void LogPluginInstanceDeviceEvent(ILogger logger, Guid instanceId, string eventType, string sourceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: contributed device event {EventType} onto {DeviceId}.")]
    private static partial void LogPluginInstanceContributedDeviceEvent(ILogger logger, Guid instanceId, string eventType, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: refused {Member} because its event sink is disposed.")]
    private static partial void LogPluginInstanceRefusedBecauseEvent(ILogger logger, Guid instanceId, string member);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: device discovered {SourceId} ({DeviceType}).")]
    private static partial void LogPluginInstanceDeviceDiscovered(ILogger logger, Guid instanceId, string sourceId, string deviceType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: the report for {SourceId} moved it to device {DeviceId}; the collapse of {ReplacedSources} is queued as a separate model change.")]
    private static partial void LogPluginInstanceReportMovedDevice(ILogger logger, Guid instanceId, string sourceId, Guid deviceId, string replacedSources);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: collapse into {DeviceId} (event {EventId}) replaced sources {Sources} of devices {OldDevices}, retired {Retired}, channel map {Map}.")]
    private static partial void LogPluginInstanceCollapseIntoEvent(ILogger logger, Guid instanceId, Guid deviceId, Guid? eventId, string sources, string oldDevices, string retired, string map);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Plugin instance {InstanceId}: buffering state change for {SourceId}.")]
    private static partial void LogPluginInstanceBufferingStateChange(ILogger logger, Guid instanceId, string sourceId);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Plugin instance {InstanceId}: buffering canonical state change for {SourceId}.")]
    private static partial void LogPluginInstanceBufferingCanonicalState(ILogger logger, Guid instanceId, string sourceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: capability descriptor declared for {SourceId} ({DeviceType}, {Count} capabilities).")]
    private static partial void LogPluginInstanceCapabilityDescriptorDeclared(ILogger logger, Guid instanceId, string sourceId, Reeve.Contracts.Devices.Canonical.DeviceType deviceType, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: device removed {SourceId}.")]
    private static partial void LogPluginInstanceDeviceRemoved(ILogger logger, Guid instanceId, string sourceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: device state processing recovered after {Passes} failed passes.")]
    private static partial void LogPluginInstanceDeviceStateProcessing(ILogger logger, Guid instanceId, int passes);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: processing batch of {Count} state updates.")]
    private static partial void LogPluginInstanceProcessingBatchState(ILogger logger, Guid instanceId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: device {DeviceSourceId} sent a vendor payload that is not a storable JSON document; the canonical state is applied without it.")]
    private static partial void LogPluginInstanceDeviceSentVendor(ILogger logger, Guid instanceId, string deviceSourceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: source {SourceId} no longer belongs to logical device {LogicalDeviceId} (deleted or merged while its batch ran); this state update was skipped.")]
    private static partial void LogPluginInstanceSourceNoLonger(ILogger logger, Guid instanceId, string sourceId, Guid logicalDeviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: DB rejected older-over-newer current-state write + suppressed state-value publishes for {SourceId} (incoming source time {IncomingAt:o} not newer than stored); telemetry append still proceeds.")]
    private static partial void LogPluginInstanceDBRejectedOlder(ILogger logger, Guid instanceId, string sourceId, DateTimeOffset? incomingAt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: availability changed for {SourceId}: {Online}.")]
    private static partial void LogPluginInstanceAvailabilityChanged(ILogger logger, Guid instanceId, string sourceId, bool online);
}
