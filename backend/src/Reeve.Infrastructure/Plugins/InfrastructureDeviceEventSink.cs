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
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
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
    private const string StateKey = "state";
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
        LogRefusedAfterDispose(logger, instanceId, member);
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

        if (registration == null)
        {
            return null;
        }

        CacheLogicalSource(device.SourceId, registration, sourceTopic);
        var discovery = new Discovery(scope.ServiceProvider, dbContext, runtimeService, realtimeNotifier, device, origin,
            redescribeJobId, replacedSourceIds, descriptor, capabilities, sourceTopic, now);
        if (await PersistDiscoveryAsync(discovery, registration, cancellationToken) is not { } gated)
        {
            return null;
        }

        await CorrelateOnboardingAsync(scope.ServiceProvider, device.SourceId, gated.Registration.LogicalDeviceId, cancellationToken);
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
            var sourceDeviceType = await dbContext.DeviceSources
                .Where(source => source.Id == effectiveRegistration.DeviceSourceId)
                .Select(source => source.DeviceType)
                .SingleAsync(cancellationToken);
            ownershipIndex.Upsert(sourceId.Trim(), new OwnedDevice(instanceId, logicalDevice.Id, sourceDeviceType));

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
                await PublishCapabilityDescriptorAsync(dbContext, discovery.RealtimeNotifier, effectiveRegistration, applied.Descriptor, discovery.Now, cancellationToken);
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
        if (applied.Collapse is { } collapsed)
            await AfterCollapseAsync(discovery.RuntimeService, collapsed, cancellationToken).ConfigureAwait(false);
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
        await discovery.RuntimeService.NotifyRehomedAsync(rehome.OldDeviceId, rehome.TargetDeviceId, DeferLogicalDevicePush, cancellationToken);
        return new GatedRegistration(rehomed, applied);
    }

    private async Task CorrelateOnboardingAsync(IServiceProvider services, string sourceId, Guid deviceId, CancellationToken cancellationToken)
    {
        try
        {
            var correlation = services.GetRequiredService<IOnboardingCorrelationService>();
            await correlation.CorrelateDeviceAsync(
                instanceId, sourceId, deviceId.ToString(), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Plugin instance {InstanceId}: onboarding correlation for device {SourceId} failed; device discovery is unaffected.",
                instanceId, sourceId);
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
        DateTimeOffset Now);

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

    public Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (RefusedAfterDispose(nameof(DeviceStateChangedAsync))) return Task.CompletedTask;
        LogPluginInstanceBufferingCanonicalState(logger, instanceId, deviceSourceId);

        var now = systemClock.UtcNow;
        Enqueue(new DeviceStateUpdate(deviceSourceId, rawVendorPayload ?? string.Empty, now, state, state.LastUpdateUtc));

        return Task.CompletedTask;
    }

    private void Enqueue(DeviceStateUpdate update)
    {
        var bytes = Encoding.UTF8.GetByteCount(update.StateJson) + deviceIngest.QueueItemOverheadBytes;
        if (bytes > deviceIngest.SinkQueueByteBudget)
        {
            RecordQueueDrop(StateKey, "oversized");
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
                    RecordQueueDrop(StateKey, "budget");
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
        RecordQueueDrop(StateKey, "evicted");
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
            if (descriptor is not null && ChannelDeclarationRules.HasInvalidDeclaration(descriptor, out var capabilityKey, out var reason))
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

            var removal = new SourceRemoval();
            await LogicalDeviceRemoval.RunAtomicallyAsync(dbContext,
                () => RemoveSourceAsync(scope.ServiceProvider, dbContext, resolution, deviceSourceId, removal, cancellationToken),
                cancellationToken);
            if (removal.ModelRemovalRecorded) scope.ServiceProvider.GetRequiredService<IDeviceModelJobSignal>().Pulse();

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
            dbContext.DeviceSources.Remove(logicalDevice.DetachSource(source.Id, DateTimeOffset.UtcNow));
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
        await LogicalDeviceRemoval.DeleteMergeSuggestionsAsync(dbContext, logicalDevice.Id, cancellationToken);

        await LogicalDeviceRemoval.RemoveAsync(dbContext, logicalDevice, cancellationToken);
    }

    private async Task FinishSourceRemovalAsync(IServiceProvider services, ReeveDbContext dbContext, string deviceSourceId,
        SourceRemoval removal, CancellationToken cancellationToken)
    {
        if (removal.LogicalDevice is not { } logicalDevice)
        {
            ForgetLogicalSource(deviceSourceId);
            ownershipIndex.Remove(instanceId, deviceSourceId);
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
            services.GetRequiredService<IDeviceHistorySweepSignal>().Request();

            await services.GetRequiredService<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>()
                .SyncDevicesAsync([logicalDevice.Id], cancellationToken);
        }

        _offlineSince.TryRemove(CanonicalSourceKey(deviceSourceId), out _);
        ForgetLogicalSource(deviceSourceId);
        ownershipIndex.Remove(instanceId, deviceSourceId);
        _lastKnownHealth.TryRemove(deviceSourceId, out _);

        _streamPredecessors.Forget(removal.TelemetryCacheSourceIds);
    }

    private sealed class SourceRemoval
    {
        public LogicalDevice? LogicalDevice { get; set; }

        public DeviceSource? Source { get; set; }

        public List<Guid> TelemetryCacheSourceIds { get; set; } = [];

        public IReadOnlyList<string> KeptForMeters { get; set; } = [];

        public bool DeviceDeleted { get; set; }

        public bool ModelRemovalRecorded { get; set; }
    }

    private async Task ProcessUpdatesLoopAsync(CancellationToken cancellationToken)
    {
        var batcher = new StateUpdateBatcher<QueuedStateUpdate>(
            _stateUpdateChannel.Reader, MaxStateBatchSize, deviceIngest.BatchWindow, TimeProvider.System);
        var poisonFailures = new Dictionary<string, int>();
        var failedPasses = new FailedPasses();
        while (!cancellationToken.IsCancellationRequested)
        {
            var updates = new List<QueuedStateUpdate>();
            var committed = new StrongBox<bool>();
            try
            {
                await ProcessNextStateBatchAsync(batcher, updates, committed, poisonFailures, failedPasses, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogFailedPass(failedPasses, ex);
                ReslotFailedBatch(updates, poisonFailures, ex, committed.Value, cancellationToken);
                await Task.Delay(FailedPassRetryDelay, _timeProvider, cancellationToken);
            }
        }
    }

    private async Task ProcessNextStateBatchAsync(
        StateUpdateBatcher<QueuedStateUpdate> batcher,
        List<QueuedStateUpdate> updates,
        StrongBox<bool> committed,
        Dictionary<string, int> poisonFailures,
        FailedPasses failedPasses,
        CancellationToken cancellationToken)
    {
        try
        {
            await WaitForStateWorkAsync(cancellationToken);
            await batcher.ReadAsync(updates, cancellationToken, waitForFirst: false);
            foreach (var item in updates) { ReleaseState(item); _latestStateSequences.TryRemove(new KeyValuePair<string, long>(item.Update.DeviceSourceId, item.Sequence)); }
            RecoverLatestDroppedStates(updates);
            if (updates.Count == 0) return;
            metrics?.RecordDeviceIngestBatch(pluginTypeId, updates.Count);
            await ProcessBatchAsync(updates.Select(x => x.StateOnly
                ? x.Update with { StateOnly = true }
                : x.Update).ToArray(), committed, cancellationToken);
            foreach (var item in updates) poisonFailures.Remove(item.Update.DeviceSourceId);
            if (failedPasses.Count > 0)
            {
                LogStateProcessingRecovered(logger, instanceId, failedPasses.Count);
                failedPasses.Count = 0;
            }
        }
        finally
        {
            foreach (var item in updates) ReleaseState(item);
            Interlocked.Add(ref _pendingStateUpdates, -updates.Count);
        }
    }

    private void RecoverLatestDroppedStates(List<QueuedStateUpdate> updates)
    {
        if (_latestDroppedStates.IsEmpty) return;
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

    private void LogFailedPass(FailedPasses failedPasses, Exception error)
    {
        failedPasses.Count++;
        var now = Environment.TickCount64;
        var logDue = now - failedPasses.LastLogTicks >= FailureLogIntervalMs;
        if (failedPasses.Count == 1)
            logger.LogError(error, "Plugin instance {InstanceId}: error in device state processing loop; retrying.", instanceId);
        else if (logDue)
            logger.LogWarning("Plugin instance {InstanceId}: device state processing has failed {Passes} passes in a row; last error {Error}.", instanceId, failedPasses.Count, error.GetType().Name);
        if (failedPasses.Count == 1 || logDue) failedPasses.LastLogTicks = now;
    }

    private sealed class FailedPasses
    {
        public int Count { get; set; }

        public long LastLogTicks { get; set; }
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
                    RecordQueueDrop(StateKey, "failed");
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
                var dropped = false;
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
                        dropped = true;
                        break;
                    }
                }
                if (dropped) continue;
                Interlocked.Add(ref _queuedFeedBytes, publish.Bytes);
                publish.Reserved = 1;
                if (_feedMirrorChannel.Writer.TryWrite(publish))
                    _feedWakeSignal.Writer.TryWrite(true);
                else
                {
                    ReleaseFeedPublish(publish);
                    Interlocked.Decrement(ref _pendingFeedPublishes);
                }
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

        LogProcessingStateBatch(logger, instanceId, updates.Count);

        using var scope = serviceScopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var runtimeService = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();
        var realtimeNotifier = scope.ServiceProvider.GetRequiredService<IDeviceRealtimeNotifier>();

        var notifications = new List<QueuedRealtimePush>();
        var feedPublishes = new List<QueuedFeedPublish>();
        var readings = new List<TelemetryReading>();
        var deviceViews = new DeviceIngestBatch(_ingestViewCache);

        var batch = new StateBatch(dbContext, runtimeService, realtimeNotifier, deviceViews, notifications, feedPublishes, readings);

        foreach (var deviceGroup in updates.GroupBy(u => u.DeviceSourceId))
        {
            var deviceSourceId = deviceGroup.Key;
            var deviceLock = GetDeviceLock(deviceSourceId);
            await deviceLock.WaitAsync(cancellationToken);
            try
            {
                foreach (var update in deviceGroup)
                {
                    await ProcessSingleUpdateAsync(batch, update, cancellationToken);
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

    private async Task ProcessSingleUpdateAsync(StateBatch batch, DeviceStateUpdate update, CancellationToken cancellationToken)
    {
        var deviceSourceId = update.DeviceSourceId;
        var now = update.CapturedAtUtc;

        var logicalResolution = await ResolveOwnedSourceAsync(batch.RuntimeService, deviceSourceId, cancellationToken);
        if (logicalResolution == null)
        {
            return;
        }

        var predatesOffline = PredatesOfflineReport(deviceSourceId, now);
        var healthResult = predatesOffline
            ? (HealthChanged: false, PersistedHealthDiffers: false)
            : await RecordSourceHealthIfChangedAsync(
                batch.RuntimeService, deviceSourceId, logicalResolution, ContractSourceHealth.Online, now, cancellationToken,
                DeferLogicalDevicePush);
        if (healthResult.PersistedHealthDiffers)
        {
            batch.DeviceViews.Evict(logicalResolution.LogicalDeviceId);
        }

        var device = await batch.DeviceViews.GetAsync(logicalResolution.LogicalDeviceId, cancellationToken);
        if (device is null)
        {
            InvalidateLogicalSourceOwner(deviceSourceId);
            await StopMotionRepeaterAsync(deviceSourceId);
            return;
        }

        if (ReadStorableState(update) is not { } storable)
        {
            return;
        }

        var sourceObservedAtUtc = TelemetrySampleIdentity.StateOrderingInstant(
            update.CanonicalState?.LastUpdateUtc, now, telemetryIngest.SourceTimeWindow);
        var upsert = await UpsertCurrentStateAsync(
            batch.DbContext, logicalResolution, device, update, storable, sourceObservedAtUtc, cancellationToken);

        if (upsert.StateVersion < 0
            || (upsert.StateVersion == 0 && !await SourceBelongsToAsync(batch.DbContext, logicalResolution, cancellationToken)))
        {
            batch.DeviceViews.Evict(logicalResolution.LogicalDeviceId);
            InvalidateLogicalSourceOwner(deviceSourceId);
            await StopMotionRepeaterAsync(deviceSourceId);
            LogSourceLeftLogicalDevice(logger, instanceId, deviceSourceId, logicalResolution.LogicalDeviceId);
            return;
        }

        var isStaleReorder = upsert.StateVersion == 0;
        if (isStaleReorder)
        {
            LogStaleReorderRejected(logger, instanceId, deviceSourceId, sourceObservedAtUtc);
        }

        var applied = AppliedState.Of(update, logicalResolution, device, storable, upsert);
        if (!isStaleReorder)
        {
            await ApplyFreshStateAsync(batch.DbContext, applied, upsert.ReplacedPtz, predatesOffline, cancellationToken);
        }

        applied = applied.WithReportingCanonicalStateMap();
        CollectTelemetry(batch.Readings, applied);

        if (!applied.IsStaleReorder)
        {
            QueueStatePublishes(batch, applied);
        }
    }

    private StorableState? ReadStorableState(DeviceStateUpdate update)
    {
        var rawRead = ReadRawState(update.StateJson, update.CanonicalState is not null, out var rawForDb, out var stateElement);
        if (rawRead == RawStateRead.Refused)
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: device {DeviceSourceId} reported an unparseable or too-deeply-nested (> {MaxDepth}) state payload; skipping this update.",
                instanceId, update.DeviceSourceId, MaxDeviceStateJsonDepth);
            return null;
        }
        if (rawRead == RawStateRead.VendorPayloadDiscarded)
        {
            LogVendorPayloadDiscarded(logger, instanceId, update.DeviceSourceId);
        }

        if (!TryPrepareStateText(rawForDb, update.CanonicalState, out var typedStateJson, out var refusal))
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: device {DeviceSourceId} reported a state that cannot be stored ({Reason}); skipping this update.",
                instanceId, update.DeviceSourceId, refusal);
            return null;
        }

        return new StorableState(rawForDb, stateElement, typedStateJson);
    }

    private static async Task<StateUpsert> UpsertCurrentStateAsync(
        ReeveDbContext dbContext,
        PluginDeviceRuntimeResolution resolution,
        DeviceIngestView device,
        DeviceStateUpdate update,
        StorableState storable,
        DateTimeOffset? sourceObservedAtUtc,
        CancellationToken cancellationToken)
    {
        var upsertParameters = new object[]
        {
            new Npgsql.NpgsqlParameter("device_source_id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = resolution.DeviceSourceId },
            new Npgsql.NpgsqlParameter("logical_device_id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = resolution.LogicalDeviceId },
            new Npgsql.NpgsqlParameter("raw_payload_json", NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = (object?)storable.RawForDb ?? DBNull.Value },
            new Npgsql.NpgsqlParameter("typed_state_json", NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = (object?)storable.TypedStateJson ?? DBNull.Value },
            new Npgsql.NpgsqlParameter("captured_at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = update.CapturedAtUtc },
            new Npgsql.NpgsqlParameter("source_observed_at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = (object?)sourceObservedAtUtc ?? DBNull.Value },
        };
        try
        {
            if (MotionGateDecision.IsCameraType(device.DeviceType) && update.CanonicalState is Reeve.Contracts.Devices.Canonical.CameraDevice)
            {
                var replacedCamera = (await dbContext.Database.SqlQueryRaw<CameraStateUpsertResult>(CurrentStateUpsertCameraSql, upsertParameters)
                    .ToListAsync(cancellationToken)).FirstOrDefault();
                return new StateUpsert(replacedCamera?.StateVersion ?? 0, replacedCamera?.OldTypedStateJson, replacedCamera);
            }

            var replaced = (await dbContext.Database.SqlQueryRaw<StateUpsertResult>(CurrentStateUpsertSql, upsertParameters)
                .ToListAsync(cancellationToken)).FirstOrDefault();
            return new StateUpsert(replaced?.StateVersion ?? 0, replaced?.OldTypedStateJson, ReplacedPtz: null);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return new StateUpsert(StateVersion: -1, ReplacedTypedStateJson: null, ReplacedPtz: null);
        }
    }

    private async Task ApplyFreshStateAsync(
        ReeveDbContext dbContext, AppliedState applied, CameraStateUpsertResult? replacedPtz, bool predatesOffline,
        CancellationToken cancellationToken)
    {
        var update = applied.Update;
        if (replacedPtz is not null && update.CanonicalState is Reeve.Contracts.Devices.Canonical.CameraDevice camera)
        {
            await SignalPtzWindowIfMovedAsync(applied, replacedPtz, camera, cancellationToken);
        }

        if (!predatesOffline)
        {
            await ApplyCameraMotionStateAsync(update, applied.Device, applied.Resolution, cancellationToken);
        }

        if (applied.CanonicalStateMap is not null && applied.ReplacedTypedStateJson is not null && applied.FromActiveSource)
        {
            RecordStateEvents(dbContext, applied.Device.Id, applied.ReplacedTypedStateJson, applied.ActiveDescriptor,
                applied.CanonicalStateMap, update.SourceObservedAtUtc, update.CapturedAtUtc);
        }
    }

    private async Task SignalPtzWindowIfMovedAsync(
        AppliedState applied, CameraStateUpsertResult replacedRow, Reeve.Contracts.Devices.Canonical.CameraDevice camera,
        CancellationToken cancellationToken)
    {
        var declaresPtzMoving = applied.ReportingDescriptor?.Capabilities.Any(c => c.Key == "camera.ptzMoving") == true;
        var reported = new CameraPtzMembers(camera.Pan, camera.Tilt, camera.Zoom, camera.PtzPreset, camera.PtzMoving);
        if (CameraPtzSignal.ShouldSignal(declaresPtzMoving, replacedRow.OldHadState, replacedRow.Replaced, reported))
        {
            await SignalPtzWindowAsync(applied.Resolution.LogicalDeviceId,
                applied.Update.SourceObservedAtUtc ?? applied.Update.CapturedAtUtc, cancellationToken);
        }
    }

    private void CollectTelemetry(List<TelemetryReading> readings, AppliedState applied)
    {
        var update = applied.Update;
        if (update.StateOnly)
        {
            return;
        }

        if (applied.CanonicalStateMap is not null && update.CanonicalState is { } canonicalForTelemetry)
        {
            CollectCanonicalTelemetry(
                readings, applied.Device.Id, applied.Resolution.DeviceSourceId,
                applied.CanonicalStateMap, applied.ActiveDescriptor, canonicalForTelemetry.Type, update.SourceObservedAtUtc,
                update.CapturedAtUtc, canonicalForTelemetry.ReportedKeys);
            return;
        }

        CollectRawTelemetry(readings, applied);
    }

    private void CollectRawTelemetry(List<TelemetryReading> readings, AppliedState applied)
    {
        var update = applied.Update;
        foreach (var metric in ExtractScalarValues(applied.Storable.StateElement).Values)
        {
            if (metric.MetricName.Length > TelemetrySample.MaxMetricNameLength)
            {
                logger.LogWarning(
                    "Plugin instance {InstanceId}: device {DeviceSourceId} reported a metric name of {Length} characters, longer than the {Max} the telemetry column holds; that sample was dropped and the rest of the batch kept. A metric name is the series key, so it cannot be shortened without merging two series into one.",
                    instanceId, update.DeviceSourceId, metric.MetricName.Length, TelemetrySample.MaxMetricNameLength);
                continue;
            }

            readings.Add(new TelemetryReading(
                new TelemetrySeriesKey(applied.Resolution.DeviceSourceId, metric.MetricName),
                applied.Device.Id,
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
                update.CapturedAtUtc,
                update.SourceObservedAtUtc));
        }
    }

    private void QueueStatePublishes(StateBatch batch, AppliedState applied)
    {
        var update = applied.Update;
        var device = applied.Device;
        var now = update.CapturedAtUtc;
        LogUndeclaredStateChannels(logger, applied.Resolution.DeviceSourceId,
            update.CanonicalState, applied.ReportingDescriptor);
        var stateChanged = new DeviceStateChangedEvent(
            device.Id,
            applied.Storable.StateElement,
            now,
            now,
            ComputeStatePushFreshness(device.Availability, now, update.CanonicalState?.LastUpdateUtc, DeviceFreshnessLabel.ResolveTtl(device.DeviceType, freshness, device.FreshnessTtlSecondsOverride), telemetryIngest.SourceTimeWindow),
            device.DeviceType,
            AvailabilityDescriptor: device.OutboundActiveDescriptor,
            CanonicalState: applied.CanonicalStateMap)
        {
            DeviceSourceId = applied.Resolution.DeviceSourceId,
            Silent = false,
            SourceAvailabilityDescriptor = applied.ReportingDescriptor,
            SourceCanonicalState = applied.ReportingCanonicalStateMap,
            SourceState = applied.Storable.StateElement,
        };
        batch.Notifications.Add(new QueuedRealtimePush(
            PushStateChanged(batch.RealtimeNotifier, stateChanged),
            RealtimeStatePushBytes(Encoding.UTF8.GetByteCount(update.StateJson), applied.CanonicalStateMap, applied.ReportingCanonicalStateMap)));

        if (applied.FromActiveSource)
        {
            QueueActiveSourceFeedPublishes(batch.FeedPublishes, applied);
        }
    }

    private void QueueActiveSourceFeedPublishes(List<QueuedFeedPublish> feedPublishes, AppliedState applied)
    {
        var update = applied.Update;
        var device = applied.Device;
        var now = update.CapturedAtUtc;
        var activeDescriptor = applied.ActiveDescriptor;
        var carriedCanonicalState = update.CanonicalState is { } canonicalForCarry
            ? Automations.Triggers.CanonicalCapabilityValueReader.BuildAll(
                CanonicalDeviceStateReader.From(canonicalForCarry), activeDescriptor)
            : null;

        var snapshot = new DeviceStateSnapshot(
            device.Id, device.ActiveExternalId, applied.Storable.RawForDb ?? string.Empty, now,
            SourceTimestampUtc: update.CanonicalState?.LastUpdateUtc)
        {
            CanonicalState = carriedCanonicalState,
        };
        var stateWrite = Automations.Triggers.DeviceStateWriteBuilder.For(
            fromActiveSource: true, applied.Resolution.DeviceSourceId,
            applied.StateVersion, update.CanonicalState is not null, applied.ReplacedTypedStateJson, activeDescriptor);
        var replacedTextBytes = stateWrite?.Replaced is null ? 0 : Encoding.UTF8.GetByteCount(applied.ReplacedTypedStateJson!);
        feedPublishes.Add(PublishState(deviceStateFeed, snapshot, stateWrite, deviceIngest.QueueItemOverheadBytes + replacedTextBytes));

        if (update.CanonicalState is { } canonicalForSnapshot && applied.CanonicalStateMap is not null)
        {
            var typedSnapshot = TypedDeviceSnapshots.Build(
                device.Id, device.ActiveExternalId, device.DeviceType, device.Availability,
                CanonicalDeviceStateReader.From(canonicalForSnapshot), now, activeDescriptor);
            feedPublishes.Add(PublishTypedState(typedDeviceStateFeed, typedSnapshot, applied.CanonicalStateMap,
                new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(applied.Resolution.DeviceSourceId, applied.StateVersion), deviceIngest.QueueItemOverheadBytes));
        }
    }

    private sealed record StateBatch(
        ReeveDbContext DbContext,
        IPluginDeviceRuntimeService RuntimeService,
        IDeviceRealtimeNotifier RealtimeNotifier,
        DeviceIngestBatch DeviceViews,
        List<QueuedRealtimePush> Notifications,
        List<QueuedFeedPublish> FeedPublishes,
        List<TelemetryReading> Readings);

    private sealed record StorableState(string? RawForDb, JsonElement? StateElement, string? TypedStateJson);

    private sealed record StateUpsert(long StateVersion, string? ReplacedTypedStateJson, CameraStateUpsertResult? ReplacedPtz);

    private sealed record AppliedState(
        DeviceStateUpdate Update,
        PluginDeviceRuntimeResolution Resolution,
        DeviceIngestView Device,
        StorableState Storable,
        long StateVersion,
        string? ReplacedTypedStateJson,
        CapabilityAvailabilityDescriptor? ActiveDescriptor,
        CapabilityAvailabilityDescriptor? ReportingDescriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalStateMap,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? ReportingCanonicalStateMap)
    {
        public bool IsStaleReorder => StateVersion == 0;

        public bool FromActiveSource => Device.ActiveSourceId == Resolution.DeviceSourceId;

        public static AppliedState Of(
            DeviceStateUpdate update, PluginDeviceRuntimeResolution resolution, DeviceIngestView device,
            StorableState storable, StateUpsert upsert)
        {
            var activeDescriptor = device.ActiveDescriptor;
            var canonicalStateMap = StateMapOf(update.CanonicalState, activeDescriptor);
            var reportingDescriptor = device.ActiveSourceId == resolution.DeviceSourceId
                ? activeDescriptor
                : device.DescriptorOf(resolution.DeviceSourceId);
            return new AppliedState(update, resolution, device, storable, upsert.StateVersion, upsert.ReplacedTypedStateJson,
                activeDescriptor, reportingDescriptor, canonicalStateMap, ReportingCanonicalStateMap: null);
        }

        public AppliedState WithReportingCanonicalStateMap() => this with
        {
            ReportingCanonicalStateMap = FromActiveSource
                ? CanonicalStateMap
                : StateMapOf(Update.CanonicalState, ReportingDescriptor),
        };

        private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? StateMapOf(
            CanonicalDevice? state, CapabilityAvailabilityDescriptor? descriptor) =>
            state is null ? null : CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(state), descriptor);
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
                    var typedSnapshot = TypedDeviceSnapshots.Build(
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
        var i = 0;
        while (i < json.Length)
        {
            if (json[i] != '\\') { i++; continue; }
            if (!TryReadUnicodeEscape(json, i, out var code)) { i += 2; continue; }
            if (code == 0 || char.IsLowSurrogate((char)code)) return true;
            if (!char.IsHighSurrogate((char)code)) { i += 6; continue; }
            if (!TryReadUnicodeEscape(json, i + 6, out var low) || !char.IsLowSurrogate((char)low)) return true;
            i += 12;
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
    private static partial void LogRefusedAfterDispose(ILogger logger, Guid instanceId, string member);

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
    private static partial void LogStateProcessingRecovered(ILogger logger, Guid instanceId, int passes);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: processing batch of {Count} state updates.")]
    private static partial void LogProcessingStateBatch(ILogger logger, Guid instanceId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: device {DeviceSourceId} sent a vendor payload that is not a storable JSON document; the canonical state is applied without it.")]
    private static partial void LogVendorPayloadDiscarded(ILogger logger, Guid instanceId, string deviceSourceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId}: source {SourceId} no longer belongs to logical device {LogicalDeviceId} (deleted or merged while its batch ran); this state update was skipped.")]
    private static partial void LogSourceLeftLogicalDevice(ILogger logger, Guid instanceId, string sourceId, Guid logicalDeviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: DB rejected older-over-newer current-state write + suppressed state-value publishes for {SourceId} (incoming source time {IncomingAt:o} not newer than stored); telemetry append still proceeds.")]
    private static partial void LogStaleReorderRejected(ILogger logger, Guid instanceId, string sourceId, DateTimeOffset? incomingAt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin instance {InstanceId}: availability changed for {SourceId}: {Online}.")]
    private static partial void LogPluginInstanceAvailabilityChanged(ILogger logger, Guid instanceId, string sourceId, bool online);
}
