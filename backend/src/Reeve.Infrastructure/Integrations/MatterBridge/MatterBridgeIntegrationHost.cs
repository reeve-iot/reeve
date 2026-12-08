using Reeve.Application.Plugins;
using Reeve.Contracts.Devices;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using IDeviceAccessChangeSource = Reeve.Application.Devices.IDeviceAccessChangeSource;
using Reeve.Application.Integrations;
using Reeve.Cluster;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Automations;
using Reeve.Workloads.Abstractions;
using Reeve.MatterBridge.Protocol;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal sealed partial class MatterBridgeIntegrationHost : IMatterBridgeIntegrationHost, IMatterBridgeSessionInbound, IAsyncDisposable
{
    private static readonly PluginManifestPermissions Requested = new(
        Codes:
        [
            PluginPermissions.DevicesRead,
            PluginPermissions.DevicesControl,
            PluginPermissions.ScenesControl,
            PluginPermissions.Settings,
        ],
        RequiredCodes: [],
        DeviceTypeNames: [],
        Hosts: []);

    private readonly IServiceScopeFactory serviceScopeFactory;
    private readonly InfrastructureDeviceStateFeed deviceStateFeed;
    private readonly InfrastructureTypedDeviceStateFeed typedDeviceStateFeed;
    private readonly InfrastructureDeviceEventFeed deviceEventFeed;
    private readonly IPluginDeviceOwnershipIndex ownershipIndex;
    private readonly ILoggerFactory loggerFactory;
    private readonly IPluginHostServicesFactory hostServicesFactory;
    private readonly IPluginSystemUserResolver systemUserResolver;
    private readonly ISystemClock systemClock;
    private readonly IMatterBridgeLinkGate linkGate;
    private readonly IMatterBridgeSessionChannel sessionChannel;
    private readonly IDeviceAccessChangeSource accessChangeSource;
    private readonly IClusterGenerations generations;
    private readonly IClusterScopeAccessor scopes;
    private readonly MatterBridgeStateSignal stateSignal;
    private readonly IMatterBridgeInboundFrameRelay inboundFrameRelay;
    private readonly IMatterBridgeLiveStateRelay liveStateRelay;
    private readonly IMatterBridgeButtonPressRelay buttonPressRelay;
    private readonly IMatterBridgeLiveStateReader liveStateReader;
    private readonly DomainMetrics metrics;
    private readonly bool clustered;
    private readonly ILogger<MatterBridgeIntegrationHost> logger;
    private readonly ISystemAlertBus? systemAlertBus;

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim reloadGate = new(1, 1);
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan configReconcileInterval;
    private readonly CancellationTokenSource reconcileStop = new();

    private readonly SemaphoreSlim configWake = new(0, 1);
    private Task? reconcileLoop;
    private string? lastStartFailure;
    private MatterBridgeOptions? failedStartOptions;
    private bool missingIdentityLogged;
    private int stopped;

    private IDisposable? accessChangeSubscription;

    private IDisposable? stateSignalSubscription;

    private IDisposable? inboundFrameSubscription;

    private RunningLink? link;

    private int disposed;

    public MatterBridgeIntegrationHost(
        IServiceScopeFactory serviceScopeFactory,
        InfrastructureDeviceStateFeed deviceStateFeed,
        InfrastructureTypedDeviceStateFeed typedDeviceStateFeed,
        InfrastructureDeviceEventFeed deviceEventFeed,
        IPluginDeviceOwnershipIndex ownershipIndex,
        ILoggerFactory loggerFactory,
        IPluginHostServicesFactory hostServicesFactory,
        IPluginSystemUserResolver systemUserResolver,
        ISystemClock systemClock,
        IMatterBridgeLinkGate linkGate,
        IMatterBridgeSessionChannel sessionChannel,
        IMatterBridgeInboundFrameRelay inboundFrameRelay,
        IMatterBridgeLiveStateRelay liveStateRelay,
        IMatterBridgeButtonPressRelay buttonPressRelay,
        IMatterBridgeLiveStateReader liveStateReader,
        IOwnershipCoordinationMode coordinationMode,
        IDeviceAccessChangeSource accessChangeSource,
        IClusterGenerations generations,
        IClusterScopeAccessor scopes,
        MatterBridgeStateSignal stateSignal,
        DomainMetrics metrics,
        ILogger<MatterBridgeIntegrationHost> logger,
        ISystemAlertBus? systemAlertBus = null,
        [FromKeyedServices("matter-bridge-reconcile")] TimeProvider? timeProvider = null,
        TimeSpan? configReconcileInterval = null)
    {
        this.serviceScopeFactory = serviceScopeFactory;
        this.deviceStateFeed = deviceStateFeed;
        this.typedDeviceStateFeed = typedDeviceStateFeed;
        this.deviceEventFeed = deviceEventFeed;
        this.ownershipIndex = ownershipIndex;
        this.loggerFactory = loggerFactory;
        this.hostServicesFactory = hostServicesFactory;
        this.systemUserResolver = systemUserResolver;
        this.systemClock = systemClock;
        this.linkGate = linkGate;
        this.sessionChannel = sessionChannel;
        this.inboundFrameRelay = inboundFrameRelay;
        this.liveStateRelay = liveStateRelay;
        this.buttonPressRelay = buttonPressRelay;
        this.metrics = metrics;
        this.liveStateReader = liveStateReader;
        clustered = coordinationMode.IsClustered;
        this.accessChangeSource = accessChangeSource;
        this.generations = generations;
        this.scopes = scopes;
        this.stateSignal = stateSignal;
        this.logger = logger;
        this.systemAlertBus = systemAlertBus;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.configReconcileInterval = configReconcileInterval ?? TimeSpan.FromSeconds(30);
    }

    public Guid BridgeInstanceId => MatterBridgeWellKnownIds.MatterBridge;

    public ValueTask IngestDataAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default) =>
        link is { } running
            ? running.IngestDataAsync(envelope, cancellationToken)
            : new ValueTask(ForwardInboundFrameAsync(envelope, cancellationToken));

    private async Task ForwardInboundFrameAsync(SessionEnvelope envelope, CancellationToken ct)
    {
        if (await inboundFrameRelay.TryForwardAsync(envelope, ct).ConfigureAwait(false))
        {
            return;
        }

        logger.LogWarning(
            "Matter bridge DROPPED an inbound {DataKind} DATA frame (messageId {MessageId}): this replica holds the bridge session but not the matter-bridge-link, and the frame could not be forwarded to the link owner.",
            envelope.DataKind, envelope.MessageId);
    }

    private Task OnForwardedInboundFrameAsync(SessionEnvelope envelope, CancellationToken ct) =>
        link is { } running ? running.IngestDataAsync(envelope, ct).AsTask() : Task.CompletedTask;

    public bool LinkRunning => link is not null;

    public MatterBridgeCommissioningState? LastCommissioningState => link?.LastCommissioningState;

    public MatterBridgeFabricList? LastFabricList => link?.LastFabricList;

    public Task ResyncExposureAsync(CancellationToken ct)
    {
        var running = link
            ?? throw new InvalidOperationException("The Matter bridge integration is not started.");
        running.RequestRebuild();
        return Task.CompletedTask;
    }

    private Task RebuildIfLinkedAsync(CancellationToken ct)
    {
        link?.RequestRebuild();
        return Task.CompletedTask;
    }

    public async Task RemoveFabricAsync(int fabricIndex, CancellationToken ct)
    {
        var running = link
            ?? throw new InvalidOperationException("The Matter bridge integration is not started.");
        await running.RemoveFabricAsync(fabricIndex, ct).ConfigureAwait(false);
    }

    public async Task<MatterBridgeCommissioningState?> OpenCommissioningWindowAsync(CancellationToken ct)
    {
        var running = link
            ?? throw new InvalidOperationException("The Matter bridge integration is not started.");
        return await running.OpenCommissioningWindowAsync(ct).ConfigureAwait(false);
    }

    public async Task<MatterBridgeCommissioningState?> RotatePairingCodeAsync(CancellationToken ct)
    {
        var running = link
            ?? throw new InvalidOperationException("The Matter bridge integration is not started.");
        return await running.RotatePairingCodeAsync(ct).ConfigureAwait(false);
    }

    internal void AttachLinkForTest(RunningLink running) => link = running;

    internal RunningLink? LinkForTest => link;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        linkGate.Bind(ct => EnterLinkAsync(ct), ExitLinkAsync);

        accessChangeSubscription = accessChangeSource.Subscribe(OnAccessChanged);
        stateSignalSubscription = stateSignal.Subscribe(OnStateChanged);

        inboundFrameSubscription = inboundFrameRelay.Subscribe(OnForwardedInboundFrameAsync);

        reconcileLoop = ReconcileConfigLoopAsync(reconcileStop.Token);
        return Task.CompletedTask;
    }

    private void OnAccessChanged() => link?.RequestRebuild();

    private void OnStateChanged()
    {
        WakeConfigPass();
        link?.RequestRebuild();
    }

    private void WakeConfigPass()
    {
        try
        {
            if (configWake.CurrentCount == 0) configWake.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    public void OnBridgeSessionOpened()
    {
        if (link is not { } running) return;
        running.ResetContentDedupBaseline();
        running.HealOnSessionOpened();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }
        Interlocked.Exchange(ref stopped, 1);
        await StopReconcileLoopAsync().ConfigureAwait(false);
        await ExitLinkAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReloadAsync(CancellationToken ct)
    {
        await reloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ExitLinkAsync(ct).ConfigureAwait(false);
            if (linkGate.IsOwner && Volatile.Read(ref stopped) == 0)
            {
                await EnterLinkAsync(ct).ConfigureAwait(false);
            }
        }
        finally { reloadGate.Release(); }
    }

    private LinkConfig? ReadLinkConfig()
    {
        using (scopes.BeginBackground())
        {
            if (generations.TryPin() is not { } pinned) return null;
            return new LinkConfig(
                pinned,
                pinned.Get<MatterBridgeState>(MatterBridgeReconciler.Type).Options,
                GrantKeyStateOf(pinned));
        }
    }

    private static PluginGrantTypeState GrantKeyStateOf(IGeneration pinned) =>
        pinned.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).KeyState(MatterBridgeWellKnownIds.AdapterType);

    private sealed record LinkConfig(IGeneration Pin, MatterBridgeOptions Options, PluginGrantTypeState Grant);

    private async Task ReconcileConfigLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(configReconcileInterval, timeProvider);
        Task<bool>? tick = null;
        Task? wake = null;
        while (true)
        {
            tick ??= timer.WaitForNextTickAsync(ct).AsTask();
            wake ??= configWake.WaitAsync(ct);
            await Task.WhenAny(tick, wake).ConfigureAwait(false);
            var ticked = tick.IsCompleted;
            if (ticked)
            {
                await tick.ConfigureAwait(false);
                tick = null;
            }
            if (wake.IsCompleted)
            {
                await wake.ConfigureAwait(false);
                wake = null;
            }

            await reloadGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!linkGate.IsOwner)
                {
                    lastStartFailure = null;
                    failedStartOptions = null;
                    if (link is not null)
                    {
                        await ExitLinkAsync(ct).ConfigureAwait(false);
                    }
                    continue;
                }

                if (ReadLinkConfig() is not { } current)
                {
                    continue;
                }
                if (!linkGate.IsOwner)
                {
                    if (link is not null)
                    {
                        await ExitLinkAsync(ct).ConfigureAwait(false);
                    }
                    continue;
                }

                var running = link;
                if (!current.Options.Enabled)
                {
                    lastStartFailure = null;
                    failedStartOptions = null;
                }
                if (running is null)
                {
                    if (current.Options.Enabled && (ticked || current.Options != failedStartOptions))
                    {
                        await EnterLinkAsync(ct, current).ConfigureAwait(false);
                    }
                }
                else if (!current.Options.Enabled || running.Options != current.Options || !running.GrantState.Matches(current.Grant))
                {
                    await ExitLinkAsync(ct).ConfigureAwait(false);
                    if (current.Options.Enabled && linkGate.IsOwner)
                    {
                        await EnterLinkAsync(ct, current).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Matter bridge failed to reconcile saved configuration.");
            }
            finally { reloadGate.Release(); }
        }
    }

    private async Task EnterLinkAsync(CancellationToken ct, LinkConfig? loaded = null)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }
            if (Volatile.Read(ref stopped) != 0 || !linkGate.IsOwner)
            {
                return;
            }
            if (link is not null)
            {
                return;
            }

            var config = loaded ?? ReadLinkConfig();
            if (config is null)
            {
                logger.LogDebug("Matter bridge start is deferred: this replica does not serve yet; the next pass starts the link.");
                return;
            }
            var options = config.Options;
            if (!options.Enabled)
            {
                missingIdentityLogged = false;
                logger.LogInformation("Matter bridge integration is not enabled in saved configuration; not starting.");
                return;
            }
            if (options.BridgeIdentityId is null || options.BridgeIdentityId == Guid.Empty)
            {
                if (!missingIdentityLogged)
                {
                    logger.LogWarning("Matter bridge integration is enabled but has no BridgeIdentityId; not starting (nothing to act as).");
                    missingIdentityLogged = true;
                }
                else
                {
                    logger.LogDebug("Matter bridge remains stopped because its saved configuration has no BridgeIdentityId.");
                }
                return;
            }

            failedStartOptions = options;
            var built = await BuildLinkAsync(config, ct).ConfigureAwait(false);
            failedStartOptions = null;
            link = built;
            missingIdentityLogged = false;
            lastStartFailure = null;
            LogIntegrationStarted(logger, options.InstanceId, options.BridgeIdentityId);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                logger.LogDebug("Matter bridge start was canceled during shutdown.");
            }
            else
            {
                var failure = $"{ex.GetType().FullName}: {ex.Message}";
                if (string.Equals(lastStartFailure, failure, StringComparison.Ordinal))
                {
                    logger.LogDebug(ex, "Matter bridge start remains stopped after the same failure.");
                }
                else
                {
                    logger.LogError(ex, "Failed to start the Matter bridge integration; it will remain stopped.");
                    lastStartFailure = failure;
                }
            }
            if (link is not null)
            {
                try { await link.DisposeAsync().ConfigureAwait(false); } catch { }
                link = null;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ExitLinkAsync(CancellationToken ct)
    {
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            lastStartFailure = null;
            if (link is null)
            {
                return;
            }

            var toDispose = link;
            link = null;
            try { await toDispose.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { logger.LogWarning(ex, "Error tearing down the Matter bridge link."); }
            logger.LogInformation("Matter bridge integration stopped.");
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<RunningLink> BuildLinkAsync(LinkConfig config, CancellationToken ct)
    {
        var options = config.Options;
        var instanceId = MatterBridgeWellKnownIds.MatterBridge;
        using var ingestViewScope = serviceScopeFactory.CreateScope();
        var ingestViewCache = ingestViewScope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>();

        var eventSink = new InfrastructureDeviceEventSink(
            instanceId,
            serviceScopeFactory,
            ingestViewCache,
            deviceStateFeed,
            typedDeviceStateFeed,
            deviceEventFeed,
            systemClock,
            loggerFactory.CreateLogger<InfrastructureDeviceEventSink>(),
            MatterBridgeWellKnownIds.AdapterType,
            ownershipIndex);

        var issueRegistry = new PluginIssueRegistry(
            instanceId,
            serviceScopeFactory,
            systemClock,
            loggerFactory.CreateLogger($"MatterBridge.{instanceId:N}.IssueRegistry"),
            systemAlertBus);

        IPluginHostServices? hostServices = null;
        try
        {
            var systemUserId = await systemUserResolver.GetSystemUserIdAsync(ct).ConfigureAwait(false);

            hostServices = await hostServicesFactory.CreateAsync(
                new PluginHostServicesContext(
                    PluginHostServicesFlow.SteadyState,
                    InstanceId: instanceId,
                    IdIsPluginInstance: false,
                    RepositoryId: PluginGrant.BundledRepositoryId,
                    PluginTypeId: MatterBridgeWellKnownIds.AdapterType,
                    Requested: Requested,
                    SystemUserId: systemUserId,
                    Logger: loggerFactory.CreateLogger($"MatterBridge.{instanceId:N}"),
                    DeviceEvents: eventSink,
                    IssueRegistry: issueRegistry,
                    BuiltOn: config.Pin),
                ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var running = new RunningLink(
                options,
                hostServices,
                serviceScopeFactory,
                systemClock,
                eventSink,
                deviceEventFeed,
                typedDeviceStateFeed,
                liveStateRelay,
                buttonPressRelay,
                liveStateReader,
                generations,
                scopes,
                clustered,
                linkGate.EnsureOwner,
                () => linkGate.IsOwner,
                metrics,
                RebuildIfLinkedAsync,
                sessionChannel,
                loggerFactory.CreateLogger<RunningLink>())
            {
                TimeProvider = timeProvider,
                GrantState = config.Grant,
            };

            await running.StartAsync(ct).ConfigureAwait(false);
            return running;
        }
        catch
        {
            if (hostServices is IAsyncDisposable hostServicesDisposable)
            {
                try { await hostServicesDisposable.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanupException)
                {
                    logger.LogWarning(cleanupException, "Matter bridge failed to dispose partially built host services.");
                }
            }
            try { await eventSink.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanupException)
            {
                logger.LogWarning(cleanupException, "Matter bridge failed to dispose a partially built event sink.");
            }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }
        try { accessChangeSubscription?.Dispose(); } catch { }
        try { stateSignalSubscription?.Dispose(); } catch { }
        try { inboundFrameSubscription?.Dispose(); } catch { }
        Interlocked.Exchange(ref stopped, 1);
        await StopReconcileLoopAsync().ConfigureAwait(false);

        await ExitLinkAsync(CancellationToken.None).ConfigureAwait(false);
        reconcileStop.Dispose();
    }

    private async Task StopReconcileLoopAsync()
    {
        await reconcileStop.CancelAsync().ConfigureAwait(false);
        if (reconcileLoop is not { } loop)
        {
            return;
        }

        try { await loop.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogWarning(ex, "Matter bridge configuration reconciliation stopped with an error."); }
        finally { reconcileLoop = null; }
    }


    internal sealed partial class RunningLink : IAsyncDisposable
    {
        private readonly MatterBridgeOptions options;
        internal MatterBridgeOptions Options => options;

        internal PluginGrantTypeState GrantState { get; init; } = PluginGrantTypeState.None;
        private readonly IPluginHostServices hostServices;
        private readonly IServiceScopeFactory scopeFactory;
        private readonly ISystemClock systemClock;
        private readonly InfrastructureDeviceEventSink eventSink;
        private readonly InfrastructureDeviceEventFeed deviceEventFeed;
        private readonly ILogger<RunningLink> logger;

        private readonly IMatterBridgeSessionChannel sessionChannel;
        private readonly InfrastructureTypedDeviceStateFeed typedDeviceStateFeed;
        private readonly IMatterBridgeLiveStateRelay liveStateRelay;
        private readonly IMatterBridgeButtonPressRelay pressRelay;
        private readonly IMatterBridgeLiveStateReader liveStateReader;
        private readonly IClusterGenerations generations;
        private readonly IClusterScopeAccessor scopes;
        private readonly bool clustered;
        private readonly Action ensureOwner;
        private readonly Func<bool> isOwner;
        private readonly DomainMetrics metrics;
        private readonly SemaphoreSlim healGate = new(1, 1);
        private int forcedHealPending;
        private int healPending;
        private long lastForcedPassTicks;
        private bool sessionObserved;
        private Guid? lastObservedSessionId;
        private Guid? pendingSessionId;
        private int completedHealPassCount;
        private int disposed;
        private readonly Func<CancellationToken, Task> reconcileExposure;
        private readonly InfrastructureTypedDeviceStateFeed.CanonicalStateHandler stateHandler;
        private readonly Func<DeviceEventSnapshot, CancellationToken, Task> eventHandler;
        private IDisposable? liveStateSubscription;
        private IDisposable? pressSubscription;
        private readonly Lazy<MatterBridgeButtonPressDedup?> pressDedup;
        internal const string CommissioningProjectionKey = "lastCommissioningState";
        internal const string FabricListProjectionKey = "lastFabricList";

        private readonly CancellationTokenSource cts = new();
        private readonly object snapshotLock = new();
        private readonly SemaphoreSlim commissioningProjectionLock = new(1, 1);
        private readonly SemaphoreSlim fabricProjectionLock = new(1, 1);
        private MatterBridgeCommissioningState? lastPersistedCommissioningState;
        private MatterBridgeFabricList? lastPersistedFabricList;
        private bool hasPersistedCommissioningState;
        private bool hasPersistedFabricList;
        private long linkSequence;

        private const int MaxDedupEntries = 4096;
        private readonly object dedupLock = new();
        private readonly Dictionary<string, MatterBridgeCommandResponse?> commandResponseCache = new(StringComparer.Ordinal);
        private readonly Queue<string> commandDedupOrder = new();

        private volatile IReadOnlyDictionary<Guid, DeviceType> exposedVisibleDevices = new Dictionary<Guid, DeviceType>();

        private readonly object gateLock = new();

        [SingleNodeState("Resettable per-device content and availability deduplication baseline.")]
        private volatile ConcurrentDictionary<Guid, LastSentState> lastSentStates = new();
        [SingleNodeState("Per-device send gates serialize bridge state delivery on this link owner.")]
        private readonly ConcurrentDictionary<Guid, SemaphoreSlim> stateSendGates = new();
        [SingleNodeState("Last state known to have reached the bridge, including deduplicated content.")]
        private readonly ConcurrentDictionary<Guid, HeldState> heldStates = new();
        [SingleNodeState("Avoids re-reading an unchanged database row that has no bridgeable canonical state.")]
        private readonly ConcurrentDictionary<Guid, MatterBridgeLiveStateProbe> unprojectableStates = new();

        private sealed record LastSentState(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> CanonicalState, bool Online);
        private sealed record HeldState(Guid SourceId, long Version, bool Online);

        internal IReadOnlyDictionary<Guid, DeviceType> ExposedVisibleDevicesForTest => exposedVisibleDevices;

        internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

        internal TimeSpan PeriodicRebuildInterval { get; init; } = TimeSpan.FromSeconds(25);

        internal TimeSpan ForcedResyncInterval { get; init; } = TimeSpan.FromMinutes(10);

        private readonly SemaphoreSlim rebuildSignal = new(0, 1);
        private int rebuildRequested;
        private Task? rebuildLoop;
        private long revision;
        private bool started;

        private Action<string, object?>? publishObserverForTest;

        public MatterBridgeCommissioningState? LastCommissioningState { get; private set; }
        public MatterBridgeFabricList? LastFabricList { get; private set; }

        private const int DefaultCommissioningReplyTimeoutMs = 5000;
        private int commissioningReplyTimeoutMs = DefaultCommissioningReplyTimeoutMs;
        private readonly object commissioningWaitersLock = new();
        private readonly List<CommissioningWaiter> commissioningWaiters = new();

        private sealed record CommissioningWaiter(
            Func<MatterBridgeCommissioningState, bool> Predicate,
            TaskCompletionSource<MatterBridgeCommissioningState> Completion);

        private readonly object fabricListWaitersLock = new();
        private readonly List<FabricListWaiter> fabricListWaiters = new();

        private sealed record FabricListWaiter(
            Func<MatterBridgeFabricList, bool> Predicate,
            TaskCompletionSource<MatterBridgeFabricList> Completion);

        public RunningLink(
            MatterBridgeOptions options,
            IPluginHostServices hostServices,
            IServiceScopeFactory scopeFactory,
            ISystemClock systemClock,
            InfrastructureDeviceEventSink eventSink,
            InfrastructureDeviceEventFeed deviceEventFeed,
            InfrastructureTypedDeviceStateFeed typedDeviceStateFeed,
            IMatterBridgeLiveStateRelay liveStateRelay,
            IMatterBridgeButtonPressRelay pressRelay,
            IMatterBridgeLiveStateReader liveStateReader,
            IClusterGenerations generations,
            IClusterScopeAccessor scopes,
            bool clustered,
            Action ensureOwner,
            Func<bool> isOwner,
            DomainMetrics metrics,
            Func<CancellationToken, Task> reconcileExposure,
            IMatterBridgeSessionChannel sessionChannel,
            ILogger<RunningLink> logger)
        {
            this.options = options;
            this.hostServices = hostServices;
            this.scopeFactory = scopeFactory;
            this.systemClock = systemClock;
            this.eventSink = eventSink;
            this.deviceEventFeed = deviceEventFeed;
            this.typedDeviceStateFeed = typedDeviceStateFeed;
            this.liveStateRelay = liveStateRelay;
            this.pressRelay = pressRelay;
            this.liveStateReader = liveStateReader;
            this.generations = generations;
            this.scopes = scopes;
            this.clustered = clustered;
            this.ensureOwner = ensureOwner;
            this.isOwner = isOwner;
            this.metrics = metrics;
            this.reconcileExposure = reconcileExposure;
            this.sessionChannel = sessionChannel;
            this.logger = logger;
            linkSequence = (systemClock.UtcNow - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;
            stateHandler = HandleTypedStateAsync;
            eventHandler = HandleDeviceEventAsync;
            pressDedup = new Lazy<MatterBridgeButtonPressDedup?>(() => clustered ? new MatterBridgeButtonPressDedup(TimeProvider) : null);
        }

        internal string Instance => options.InstanceId;

        private IDeviceReadAccess DeviceRead =>
            hostServices.TryGet<IDeviceReadAccess>()
                ?? throw new InvalidOperationException("Matter bridge requires the 'devices.read' capability.");
        private IDeviceControlAccess DeviceControl =>
            hostServices.TryGet<IDeviceControlAccess>()
                ?? throw new InvalidOperationException("Matter bridge requires the 'devices.control' capability.");
        private void RequireSceneControlGrant()
        {
            if (hostServices.TryGet<ISceneControlAccess>() is null)
                throw new InvalidOperationException("Matter bridge requires the 'scenes.control' capability.");
        }

        public Task StartAsync(CancellationToken ct)
        {
            typedDeviceStateFeed.SubscribeCanonical(stateHandler);
            liveStateSubscription = liveStateRelay.Subscribe(OnRelayedStateAsync, async token =>
            {
                await reconcileExposure(token).ConfigureAwait(false);
                await HealLiveStateAsync(token).ConfigureAwait(false);
            });

            deviceEventFeed.Subscribe(eventHandler);
            pressSubscription = pressRelay.Subscribe(OnForwardedPressAsync);

            started = true;

            Volatile.Write(ref rebuildRequested, 1);
            using (ExecutionContext.SuppressFlow())
            {
                rebuildLoop = Task.Run(() => RunRebuildLoopAsync(cts.Token), cts.Token);
            }
            return Task.CompletedTask;
        }

        internal async Task HealLiveStateAsync(CancellationToken ct, bool force = false)
        {
            if (!LinkActive || ct.IsCancellationRequested) return;
            bool entered;
            try { entered = await healGate.WaitAsync(0, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            if (!entered)
            {
                if (force) Interlocked.Exchange(ref forcedHealPending, 1);
                else Interlocked.Exchange(ref healPending, 1);
                return;
            }

            var runForcedPass = force;
            while (true)
            {
                try
                {
                    var proceed = true;
                    var settled = true;
                    var sentCount = 0;
                    var failedCount = 0;
                    Guid? sessionId = null;
                    if (clustered)
                    {
                        sessionId = await sessionChannel.GetBridgeSessionIdAsync(ct).ConfigureAwait(false);
                        if (sessionObserved && sessionId is not null && sessionId != lastObservedSessionId && !runForcedPass)
                        {
                            if (sessionId == pendingSessionId)
                            {
                                ResetContentDedupBaseline();
                                runForcedPass = true;
                            }
                            else
                            {
                                pendingSessionId = sessionId;
                                settled = false;
                            }
                        }
                        proceed = runForcedPass || sessionId is not null;
                    }

                    if (proceed)
                    {
                        var ids = exposedVisibleDevices.Keys.ToArray();
                        if (ids.Length != 0)
                        {
                            var probes = runForcedPass
                                ? null
                                : await liveStateReader.ProbeAsync(ids, ct).ConfigureAwait(false);
                            var candidates = new List<Guid>();
                            foreach (var id in ids)
                            {
                                if (runForcedPass)
                                {
                                    candidates.Add(id);
                                    continue;
                                }
                                if (probes is null || !probes.TryGetValue(id, out var probe)) continue;
                                if (unprojectableStates.TryGetValue(id, out var empty) && empty == probe) continue;
                                if (!heldStates.TryGetValue(id, out var held)
                                    || probe.SourceId != held.SourceId
                                    || probe.Version != held.Version
                                    || probe.Online != held.Online) candidates.Add(id);
                            }
                            if (candidates.Count != 0)
                            {
                                var states = await liveStateReader.ReadAsync(candidates, ct).ConfigureAwait(false);
                                foreach (var id in candidates)
                                {
                                    if (states.TryGetValue(id, out var state))
                                    {
                                        unprojectableStates.TryRemove(id, out _);
                                        if (await HandleLiveStateAsync(state, ct).ConfigureAwait(false)) sentCount++;
                                        else failedCount++;
                                    }
                                    else if (probes is not null && probes.TryGetValue(id, out var probe))
                                    {
                                        unprojectableStates[id] = probe;
                                    }
                                }
                            }
                        }
                    }

                    var allSendsFailed = failedCount > 0 && sentCount == 0;
                    if (clustered && settled && !allSendsFailed)
                    {
                        sessionObserved = true;
                        lastObservedSessionId = sessionId;
                        pendingSessionId = null;
                    }
                    if (runForcedPass && !allSendsFailed) Volatile.Write(ref lastForcedPassTicks, TimeProvider.GetUtcNow().UtcTicks);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) { logger.LogWarning(ex, "Matter bridge live-state heal failed; the next pass retries."); }
                finally
                {
                    healGate.Release();
                    Interlocked.Increment(ref completedHealPassCount);
                }

                var forcedPending = Interlocked.Exchange(ref forcedHealPending, 0) != 0;
                var pending = Interlocked.Exchange(ref healPending, 0) != 0;
                runForcedPass = forcedPending;
                if ((!forcedPending && !pending) || !LinkActive) return;
                bool reacquired;
                try { reacquired = await healGate.WaitAsync(0, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                if (!reacquired)
                {
                    if (forcedPending) Interlocked.Exchange(ref forcedHealPending, 1);
                    else Interlocked.Exchange(ref healPending, 1);
                    return;
                }
            }
        }

        internal void RequestRebuild()
        {
            Volatile.Write(ref rebuildRequested, 1);
            try
            {
                if (rebuildSignal.CurrentCount == 0) rebuildSignal.Release();
            }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }

        private async Task RunRebuildLoopAsync(CancellationToken token)
        {
            Interlocked.CompareExchange(ref lastForcedPassTicks, TimeProvider.GetUtcNow().UtcTicks, 0);
            var initialHealPending = true;
            while (!token.IsCancellationRequested)
            {
                var periodic = false;
                if (Volatile.Read(ref rebuildRequested) == 0)
                {
                    using var waits = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var signalled = rebuildSignal.WaitAsync(waits.Token);
                    var elapsed = Task.Delay(PeriodicRebuildInterval, TimeProvider, waits.Token);
                    var first = await Task.WhenAny(signalled, elapsed).ConfigureAwait(false);
                    await waits.CancelAsync().ConfigureAwait(false);
                    if (token.IsCancellationRequested) break;
                    periodic = first == elapsed;
                }

                Interlocked.Exchange(ref rebuildRequested, 0);
                rebuildSignal.Wait(0);
                try
                {
                    var installed = await RebuildOnceAsync(token).ConfigureAwait(false);
                    if (installed && initialHealPending)
                    {
                        initialHealPending = false;
                        await HealLiveStateAsync(token, force: true).ConfigureAwait(false);
                    }
                    else if (periodic && clustered)
                    {
                        var sinceForced = TimeProvider.GetUtcNow().UtcTicks - Volatile.Read(ref lastForcedPassTicks);
                        await HealLiveStateAsync(token, force: sinceForced >= ForcedResyncInterval.Ticks).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Matter bridge exposure rebuild failed; the next request or tick retries.");
                }
            }
        }

        internal async Task<bool> RebuildOnceAsync(CancellationToken ct)
        {
            if (!LinkActive) return false;
            var snapshot = await BuildAndInstallAsync(ct).ConfigureAwait(false);
            if (snapshot is null) return false;
            await SendCommandAsync(
                MatterBridgeCommandKinds.ExposeSnapshot,
                MatterBridgeSessionFrames.CreateExposeSnapshotCommand(snapshot),
                snapshot, ct).ConfigureAwait(false);

            ResetContentDedupBaseline();
            return true;
        }

        internal void ResetContentDedupBaseline()
        {
            lastSentStates = new ConcurrentDictionary<Guid, LastSentState>();
        }

        internal void HealOnSessionOpened()
        {
            if (Volatile.Read(ref disposed) != 0) return;
            try { _ = HealLiveStateAsync(cts.Token, force: true); }
            catch (ObjectDisposedException) { }
        }

        internal int CompletedHealPassCount => Volatile.Read(ref completedHealPassCount);

        internal async Task WaitForHealIdleForTestAsync()
        {
            await healGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            healGate.Release();
        }

        internal async Task<MatterBridgeExposeSnapshot?> BuildAndInstallAsync(CancellationToken ct)
        {
            using var scope = scopes.BeginBackground();
            if (generations.TryPin() is not { } pinned) return null;
            var state = pinned.Get<MatterBridgeState>(MatterBridgeReconciler.Type);
            if (state.Options != options || !GrantKeyStateOf(pinned).Matches(GrantState)) return null;

            var sequence = NextLinkSequence();
            var (devices, retained, exposedVisible) = await BuildExposeStateAsync(pinned, ct).ConfigureAwait(false);
            if (!DeferredActivation.ActivateAcrossTypes(
                    generations, pinned, MatterBridgeReconciler.Type, OtherTypes, _ => InstallGate(exposedVisible)))
            {
                return null;
            }

            long rev;
            lock (snapshotLock)
            {
                rev = ++revision;
            }
            return new MatterBridgeExposeSnapshot(devices, rev, retained.Count == 0 ? null : retained, sequence);
        }

        private static readonly string[] OtherTypes =
            [AccessReconciler.Type, DeviceReconciler.Type, PluginGrantConvergence.AggregateType];

        internal async Task<(IReadOnlyList<MatterBridgeExposeDevice> Devices, IReadOnlyList<string> Retained, IReadOnlyDictionary<Guid, DeviceType> ExposedVisible)> BuildExposeStateAsync(
            IGeneration pinned, CancellationToken ct)
        {
            var state = pinned.Get<MatterBridgeState>(MatterBridgeReconciler.Type);
            var deviceState = pinned.Get<DeviceState>(DeviceReconciler.Type);
            var bridgeUserId = options.BridgeIdentityId!.Value;
            var visible = await DeviceRead.GetVisibleDevicesForUserAsync(bridgeUserId, ct).ConfigureAwait(false);

            var result = new List<MatterBridgeExposeDevice>();
            var exposedVisible = new Dictionary<Guid, DeviceType>();
            var exposable = new List<(DeviceSummary Device, DeviceType Type)>();
            foreach (var device in visible)
            {
                if (!deviceState.TryGetRecord(device.Id, out var record) || record.RetiredAtUtc is not null)
                {
                    continue;
                }
                if (!Enum.TryParse<DeviceType>(record.DeviceType, ignoreCase: false, out var type)
                    || !MatterBridgeProjection.IsEligibleType(type, options.ExposeCoordinators)
                    || !state.ExposedDevices.ContainsKey(device.Id))
                {
                    continue;
                }
                exposable.Add((device with { FriendlyName = record.FriendlyName, DeviceType = record.DeviceType }, type));
            }

            var content = await liveStateReader.ReadSnapshotContentAsync(exposable.Select(e => e.Device.Id).ToArray(), ct).ConfigureAwait(false);
            foreach (var (device, type) in exposable)
            {
                var current = content.TryGetValue(device.Id, out var fresh)
                    ? device with
                    {
                        Availability = fresh.Availability,
                        CanonicalState = fresh.CanonicalState,
                        AvailabilityDescriptor = device.AvailabilityDescriptor ?? fresh.Descriptor,
                        UnmappedProperties = device.UnmappedProperties.Count == 0 && fresh.UnmappedProperties is { } props ? props.ToRecords() : device.UnmappedProperties,
                    }
                    : device;
                var exposure = state.ExposedDevices[device.Id];
                result.Add(MatterBridgeProjection.ToExposeDevice(
                    current, exposure.ExportedName, exposure.OnOffKind, content.TryGetValue(device.Id, out var read) ? read.AreaLabels : null, exposure.AppliedAutoOnOffKind));
                exposedVisible[device.Id] = type;
            }

            var retained = new List<string>();
            foreach (var (id, scene) in state.ExportedScenes.OrderBy(pair => pair.Key))
            {
                if (scene.IsEnabled)
                {
                    result.Add(MatterBridgeProjection.ToSceneExposeDevice(id, scene.Name));
                }
                else
                {
                    retained.Add(id.ToString());
                }
            }

            return (result, retained, exposedVisible);
        }

        private void InstallGate(IReadOnlyDictionary<Guid, DeviceType> exposedVisible)
        {
            lock (gateLock)
            {
                foreach (var removed in exposedVisibleDevices.Keys.Except(exposedVisible.Keys).ToArray())
                {
                    lastSentStates.TryRemove(removed, out _);
                    heldStates.TryRemove(removed, out _);
                    unprojectableStates.TryRemove(removed, out _);
                }
                exposedVisibleDevices = exposedVisible;
                lastSentStates = new ConcurrentDictionary<Guid, LastSentState>();
            }
        }

        private bool LinkActive => started || publishObserverForTest is not null;


        private Task<bool> HandleTypedStateAsync(
            TypedDeviceSnapshot snapshot,
            IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
            InfrastructureTypedDeviceStateFeed.CanonicalStateStamp stamp,
            CancellationToken ct) => HandleLiveStateAsync(new MatterBridgeLiveState(
                snapshot.LogicalDeviceId, stamp.SourceId, stamp.Version, snapshot.Online, snapshot.CapturedAtUtc, canonicalState), ct);

        private Task OnRelayedStateAsync(MatterBridgeLiveState state, CancellationToken ct) =>
            HandleLiveStateAsync(state, ct);

        private async Task<bool> HandleLiveStateAsync(MatterBridgeLiveState state, CancellationToken ct)
        {
            if (!LinkActive || !exposedVisibleDevices.ContainsKey(state.LogicalDeviceId)) return true;
            var stateGate = stateSendGates.GetOrAdd(state.LogicalDeviceId, static _ => new SemaphoreSlim(1, 1));
            await stateGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!LinkActive || !exposedVisibleDevices.ContainsKey(state.LogicalDeviceId)) return true;
                var sentStates = lastSentStates;
                if (heldStates.TryGetValue(state.LogicalDeviceId, out var held)
                    && held.SourceId == state.SourceId && state.StateVersion < held.Version) return true;
                if (sentStates.TryGetValue(state.LogicalDeviceId, out var previous)
                    && previous.Online == state.Online
                    && CanonicalStateEquality.AreSame(previous.CanonicalState, state.CanonicalState))
                {
                    heldStates[state.LogicalDeviceId] = new HeldState(state.SourceId, state.StateVersion, state.Online);
                    return true;
                }
                try
                {
                    var message = BuildStateMessage(state);
                    if (!await SendCommandAsync(MatterBridgeCommandKinds.State, MatterBridgeSessionFrames.CreateStateCommand(message), message, ct).ConfigureAwait(false))
                        return false;
                    sentStates[state.LogicalDeviceId] = new LastSentState(state.CanonicalState, state.Online);
                    heldStates[state.LogicalDeviceId] = new HeldState(state.SourceId, state.StateVersion, state.Online);
                    return true;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Matter bridge failed to publish state for device {DeviceId}.", state.LogicalDeviceId);
                    return false;
                }
            }
            finally { stateGate.Release(); }
        }

        internal MatterBridgeStateMessage BuildStateMessage(MatterBridgeLiveState state)
        {
            var seq = NextLinkSequence();
            return new MatterBridgeStateMessage(
                LogicalDeviceId: state.LogicalDeviceId.ToString(),
                CanonicalState: state.CanonicalState,
                Timestamp: state.CapturedAtUtc.ToString("O"),
                SequenceNumber: seq,
                Availability: state.Online ? "Online" : "Offline");
        }

        private long NextLinkSequence()
        {
            var now = (systemClock.UtcNow - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;
            var observed = Interlocked.Read(ref linkSequence);
            while (true)
            {
                var next = Math.Max(observed + 1, now);
                var prior = Interlocked.CompareExchange(ref linkSequence, next, observed);
                if (prior == observed) return next;
                observed = prior;
            }
        }

        private bool PressesOpen => LinkActive && Volatile.Read(ref disposed) == 0;

        private Task HandleDeviceEventAsync(DeviceEventSnapshot snapshot, CancellationToken ct)
        {
            if (!PressesOpen || snapshot.Payload.ButtonIndex is not int buttonIndex) return Task.CompletedTask;
            return DeliverPressAsync(snapshot.LogicalDeviceId, buttonIndex, snapshot.OccurredAtUtc,
                () => FireDedupKey.ForEventFire(snapshot), Guid.Empty, ct);
        }

        private Task OnForwardedPressAsync(MatterBridgeButtonPress press, CancellationToken ct) =>
            PressesOpen
                ? DeliverPressAsync(press.LogicalDeviceId, press.ButtonIndex, press.OccurredAtUtc, () => press.DedupKey, press.OriginProcessId, ct)
                : Task.CompletedTask;

        private async Task DeliverPressAsync(
            Guid deviceId, int buttonIndex, DateTimeOffset occurredAtUtc, Func<string> dedupKey, Guid origin, CancellationToken ct)
        {
            if (!exposedVisibleDevices.TryGetValue(deviceId, out var type) || type != DeviceType.SceneController) return;

            if (clustered && !isOwner()) return;

            if (pressDedup.Value is { } dedup && !dedup.Admit(dedupKey(), origin))
            {
                metrics.RecordMatterBridgeButtonPress("deduplicated");
                LogDuplicateButtonPress(logger, deviceId);
                return;
            }

            var sendGate = stateSendGates.GetOrAdd(deviceId, static _ => new SemaphoreSlim(1, 1));
            try
            {
                await sendGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var message = new MatterBridgeStateMessage(
                        LogicalDeviceId: deviceId.ToString(),
                        CanonicalState: new Dictionary<string, CanonicalCapabilityStateValue?>
                        {
                            ["scenecontroller.button"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: buttonIndex),
                        },
                        Timestamp: occurredAtUtc.ToString("O"),
                        SequenceNumber: NextLinkSequence(),
                        Availability: null);

                    var sent = await SendCommandAsync(MatterBridgeCommandKinds.State, MatterBridgeSessionFrames.CreateStateCommand(message), message, ct)
                        .ConfigureAwait(false);
                    metrics.RecordMatterBridgeButtonPress(sent ? "delivered" : "send_failed");
                }
                finally { sendGate.Release(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                metrics.RecordMatterBridgeButtonPress("send_failed");
                logger.LogWarning(ex, "Matter bridge failed to forward a button event for device {DeviceId}.", deviceId);
            }
        }

        public async ValueTask IngestDataAsync(SessionEnvelope envelope, CancellationToken ct = default)
        {
            try
            {
                switch (envelope.DataKind)
                {
                    case MatterBridgeDataKinds.CanonicalCommand:
                        if (MatterBridgeSessionFrames.TryReadCanonicalCommand(envelope) is { IsSuccess: true, Payload: { } command })
                        {
                            await HandleCanonicalCommandAsync(command).ConfigureAwait(false);
                        }
                        break;
                    case MatterBridgeDataKinds.SceneActivate:
                        if (MatterBridgeSessionFrames.TryReadSceneActivate(envelope) is { IsSuccess: true, Payload: { } activate })
                        {
                            await HandleSceneActivateAsync(activate).ConfigureAwait(false);
                        }
                        break;
                    case MatterBridgeDataKinds.SnapshotRequest:
                        if (MatterBridgeSessionFrames.TryReadSnapshotRequest(envelope) is { IsSuccess: true, Payload: { } snapshot })
                        {
                            await HandleSnapshotRequestAsync(snapshot).ConfigureAwait(false);
                        }
                        break;
                    case MatterBridgeDataKinds.MediaTicketRequest:
                        if (MatterBridgeSessionFrames.TryReadMediaTicketRequest(envelope) is { IsSuccess: true, Payload: { } mediaTicket })
                        {
                            await HandleMediaTicketRequestAsync(mediaTicket).ConfigureAwait(false);
                        }
                        break;
                    case MatterBridgeDataKinds.Commissioning:
                        if (MatterBridgeSessionFrames.TryReadCommissioningState(envelope) is { IsSuccess: true, Payload: { } state })
                        {
                            LastCommissioningState = state;
                            await commissioningProjectionLock.WaitAsync(cts.Token).ConfigureAwait(false);
                            try
                            {
                                if (!hasPersistedCommissioningState || lastPersistedCommissioningState != state)
                                {
                                    if (await PersistProjectionAsync(CommissioningProjectionKey, state).ConfigureAwait(false))
                                    {
                                        lastPersistedCommissioningState = state;
                                        hasPersistedCommissioningState = true;
                                    }
                                }
                            }
                            finally { commissioningProjectionLock.Release(); }
                            SignalCommissioningWaiters(state);
                        }
                        break;
                    case MatterBridgeDataKinds.FabricList:
                        if (MatterBridgeSessionFrames.TryReadFabricList(envelope) is { IsSuccess: true, Payload: { } list })
                        {
                            LastFabricList = list;
                            await fabricProjectionLock.WaitAsync(cts.Token).ConfigureAwait(false);
                            try
                            {
                                if (!hasPersistedFabricList || !FabricListsEqual(lastPersistedFabricList!, list))
                                {
                                    if (await PersistProjectionAsync(FabricListProjectionKey, list).ConfigureAwait(false))
                                    {
                                        lastPersistedFabricList = list;
                                        hasPersistedFabricList = true;
                                    }
                                }
                            }
                            finally { fabricProjectionLock.Release(); }
                            SignalFabricListWaiters(list);
                        }
                        break;
                    case MatterBridgeDataKinds.FabricEvent:
                        if (MatterBridgeSessionFrames.TryReadFabricEvent(envelope) is { IsSuccess: true, Payload: { } evt })
                        {
                            LogFabricChanged(logger, evt.Change, evt.Fabric.FabricIndex, evt.Fabric.RootVendorId);
                        }
                        break;
                    default:
                        LogUnroutedDataFrame(logger, envelope.DataKind);
                        break;
                }
            }
            catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
            {
                LogInboundFrameStopped(logger, ex, envelope.DataKind);
            }
            catch (ObjectDisposedException ex) when (cts.IsCancellationRequested)
            {
                LogInboundFrameStopped(logger, ex, envelope.DataKind);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Matter bridge failed to process an inbound {DataKind} DATA frame.", envelope.DataKind);
            }
        }

        internal ValueTask IngestDataForTestAsync<T>(string dataKind, T record) =>
            IngestDataAsync(SessionProtocol.CreateData(record, dataKind), CancellationToken.None);

        internal void SetPublishObserverForTest(Action<string, object?> observer) => publishObserverForTest = observer;

        internal bool RebuildRequestedForTest => Volatile.Read(ref rebuildRequested) == 1;

        internal void SetCommissioningReplyTimeoutForTest(int milliseconds) => commissioningReplyTimeoutMs = milliseconds;

        private async Task<bool> PersistProjectionAsync<T>(string settingKey, T value)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var settings = scope.ServiceProvider.GetRequiredService<IIntegrationSettingsStore>();
                await settings
                    .SaveValueAsync(MatterBridgeWellKnownIds.SettingsKey, settingKey, value, systemClock.UtcNow, cts.Token)
                    .ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                LogProjectionCacheFailed(logger, ex, settingKey);
                return false;
            }
        }

        private static bool FabricListsEqual(MatterBridgeFabricList left, MatterBridgeFabricList right) =>
            (left.Fabrics ?? []).SequenceEqual(right.Fabrics ?? []);

        internal void PushFabricListForTest(MatterBridgeFabricList list)
        {
            LastFabricList = list;
            SignalFabricListWaiters(list);
        }

        internal void PushCommissioningStateForTest(MatterBridgeCommissioningState state)
        {
            LastCommissioningState = state;
            SignalCommissioningWaiters(state);
        }

        internal async Task<bool> RefreshExposureGateForTestAsync(CancellationToken ct) =>
            await BuildAndInstallAsync(ct).ConfigureAwait(false) is not null;

        internal Task PushStateForTestAsync(
            TypedDeviceSnapshot snapshot,
            IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
            InfrastructureTypedDeviceStateFeed.CanonicalStateStamp stamp,
            CancellationToken ct) =>
            HandleTypedStateAsync(snapshot, canonicalState, stamp, ct);

        internal Task PushEventForTestAsync(DeviceEventSnapshot snapshot, CancellationToken ct) =>
            HandleDeviceEventAsync(snapshot, ct);

        internal Task PushForwardedPressForTestAsync(MatterBridgeButtonPress press, CancellationToken ct) =>
            OnForwardedPressAsync(press, ct);

        internal async Task<MatterBridgeExposeSnapshot> BuildAndStampSnapshotForTestAsync(CancellationToken ct) =>
            await BuildAndInstallAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The build installed nothing.");

        private async Task HandleCanonicalCommandAsync(MatterBridgeCanonicalCommand command)
        {
            var claim = TryClaimCorrelation(command.CorrelationId);
            if (!claim.Claimed)
            {
                if (claim.CachedResponse is { } prior)
                {
                    LogDuplicateCommandCached(logger, command.CorrelationId);
                    await SendCommandResponseAsync(prior, cts.Token).ConfigureAwait(false);
                }
                else
                {
                    LogDuplicateCommandInFlight(logger, command.CorrelationId);
                }
                return;
            }

            var sw = Stopwatch.StartNew();
            MatterBridgeCommandResponse response;

            try
            {
                if (!Guid.TryParse(command.LogicalDeviceId, out var deviceId))
                {
                    response = MatterBridgeProjection.ToErrorResponse(
                        command.CorrelationId, "NotVisible", $"Invalid logicalDeviceId '{command.LogicalDeviceId}'.", sw.Elapsed.TotalMilliseconds);
                }
                else
                {
                    try
                    {
                        ensureOwner();
                    }
                    catch (OwnershipLostException)
                    {
                        LogCommandDroppedLinkLost(logger, command.CorrelationId);
                        return;
                    }

                    try
                    {
                        var result = await DeviceControl
                            .SendCanonicalCommandForUserAsync(options.BridgeIdentityId!.Value, deviceId, command.Request, cts.Token)
                            .ConfigureAwait(false);
                        response = MatterBridgeProjection.ToCommandResponse(command.CorrelationId, result, sw.Elapsed.TotalMilliseconds);
                    }
                    catch (PluginPermissionDeniedException ex)
                    {
                        response = MatterBridgeProjection.ToErrorResponse(
                            command.CorrelationId, "NotControllable", ex.Message, sw.Elapsed.TotalMilliseconds);
                    }
                    catch (Exception ex)
                    {
                        response = MatterBridgeProjection.ToErrorResponse(
                            command.CorrelationId, "Rejected", ex.Message, sw.Elapsed.TotalMilliseconds);
                    }
                }
            }
            catch (Exception)
            {
                ReleaseClaim(command.CorrelationId);
                throw;
            }

            RememberResponse(command.CorrelationId, response);

            await SendCommandResponseAsync(response, cts.Token).ConfigureAwait(false);
        }

        private Task<bool> SendCommandResponseAsync(MatterBridgeCommandResponse response, CancellationToken ct) =>
            SendCommandAsync(
                MatterBridgeCommandKinds.CommandResponse,
                MatterBridgeSessionFrames.CreateCommandResponseCommand(response, Guid.NewGuid()),
                response, ct);

        private (bool Claimed, MatterBridgeCommandResponse? CachedResponse) TryClaimCorrelation(string correlationId)
        {
            lock (dedupLock)
            {
                if (commandResponseCache.TryGetValue(correlationId, out var existing))
                {
                    return (false, existing);
                }
                while (commandResponseCache.Count >= MaxDedupEntries && commandDedupOrder.Count > 0)
                {
                    var oldest = commandDedupOrder.Dequeue();
                    if (commandResponseCache.Remove(oldest))
                    {
                        break;
                    }
                }
                commandResponseCache[correlationId] = null;
                commandDedupOrder.Enqueue(correlationId);
                return (true, null);
            }
        }

        private void RememberResponse(string correlationId, MatterBridgeCommandResponse response)
        {
            lock (dedupLock)
            {
                if (!commandResponseCache.ContainsKey(correlationId))
                {
                    commandDedupOrder.Enqueue(correlationId);
                }
                commandResponseCache[correlationId] = response;
            }
        }

        private void ReleaseClaim(string correlationId)
        {
            lock (dedupLock)
            {
                if (commandResponseCache.TryGetValue(correlationId, out var v) && v is null)
                {
                    commandResponseCache.Remove(correlationId);
                }
            }
        }

        private const int MaxSnapshotBytes = 2 * 1024 * 1024;

        private async Task HandleSnapshotRequestAsync(MatterBridgeSnapshotRequest request)
        {
            MatterBridgeSnapshotResponse response;
            if (!Guid.TryParse(request.LogicalDeviceId, out var deviceId))
            {
                response = SnapshotFailure(request.CorrelationId, "NotVisible", $"Invalid logicalDeviceId '{request.LogicalDeviceId}'.");
            }
            else if (options.BridgeIdentityId is not { } bridgeUserId || bridgeUserId == Guid.Empty)
            {
                response = SnapshotFailure(request.CorrelationId, "NotVisible", "The bridge has no identity to read as.");
            }
            else
            {
                response = await CaptureSnapshotAsync(request.CorrelationId, bridgeUserId, deviceId).ConfigureAwait(false);
            }

            await SendSnapshotResponseAsync(response, cts.Token).ConfigureAwait(false);
        }

        private async Task<MatterBridgeSnapshotResponse> CaptureSnapshotAsync(string correlationId, Guid bridgeUserId, Guid deviceId)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var access = scope.ServiceProvider.GetRequiredService<ICameraMediaAccess>();
                var origins = scope.ServiceProvider.GetRequiredService<ICameraMediaOriginResolver>();
                var proxy = scope.ServiceProvider.GetRequiredService<CameraProxyClient>();
                var mediaOptions = scope.ServiceProvider.GetRequiredService<IOptions<CameraMediaOptions>>().Value;

                var route = await access.ResolveAsync(bridgeUserId, deviceId, cts.Token).ConfigureAwait(false);
                if (route is null)
                {
                    return SnapshotFailure(correlationId, "NoSnapshot", "This device has no camera media.");
                }

                if (route.StillWithheldBy is not null)
                {
                    return SnapshotFailure(correlationId, "Privacy", "The camera's privacy state withholds its still.");
                }

                var origin = await origins.ResolveAsync(route.PluginInstanceId, route.ExternalId, cts.Token).ConfigureAwait(false);
                var uri = origin?.ResolveSnapshotUri();
                if (origin is null || uri is null)
                {
                    return SnapshotFailure(correlationId, "NoSnapshot", "This camera has no snapshot.");
                }

                using var upstream = await proxy
                    .OpenAsync(uri, origin.Headers, cts.Token, mediaOptions.SnapshotTimeout)
                    .ConfigureAwait(false);
                if (upstream.StatusCode != HttpStatusCode.OK)
                {
                    return SnapshotFailure(correlationId, "Unreachable", $"The camera answered {(int)upstream.StatusCode}.");
                }

                using var buffer = new MemoryStream();
                var chunk = new byte[64 * 1024];
                int read;
                while ((read = await upstream.Body.ReadAsync(chunk, cts.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > MaxSnapshotBytes)
                    {
                        return SnapshotFailure(correlationId, "TooLarge", $"The frame exceeds {MaxSnapshotBytes} bytes.");
                    }
                    await buffer.WriteAsync(chunk.AsMemory(0, read), cts.Token).ConfigureAwait(false);
                }

                if (buffer.Length == 0)
                {
                    return SnapshotFailure(correlationId, "Unreachable", "The camera returned an empty frame.");
                }

                return new MatterBridgeSnapshotResponse(
                    correlationId,
                    Success: true,
                    DataBase64: Convert.ToBase64String(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
            }
            catch (Exception ex)
            {
                LogSnapshotFailed(logger, ex, deviceId);
                return SnapshotFailure(correlationId, "Unreachable", ex.Message);
            }
        }

        private static MatterBridgeSnapshotResponse SnapshotFailure(string correlationId, string errorCode, string message) =>
            new(correlationId, Success: false, ErrorCode: errorCode, ErrorMessage: message);

        private async Task HandleMediaTicketRequestAsync(MatterBridgeMediaTicketRequest request)
        {
            MatterBridgeMediaTicketResponse response;
            if (!Guid.TryParse(request.LogicalDeviceId, out var deviceId))
            {
                response = MediaTicketFailure(request.CorrelationId, "NotVisible", $"Invalid logicalDeviceId '{request.LogicalDeviceId}'.");
            }
            else if (options.BridgeIdentityId is not { } bridgeUserId || bridgeUserId == Guid.Empty)
            {
                response = MediaTicketFailure(request.CorrelationId, "NotVisible", "The bridge has no identity to read as.");
            }
            else
            {
                response = await IssueMediaTicketAsync(request.CorrelationId, bridgeUserId, deviceId).ConfigureAwait(false);
            }

            await SendMediaTicketResponseAsync(response, cts.Token).ConfigureAwait(false);
        }

        private async Task<MatterBridgeMediaTicketResponse> IssueMediaTicketAsync(string correlationId, Guid bridgeUserId, Guid deviceId)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var access = scope.ServiceProvider.GetRequiredService<ICameraMediaAccess>();
                var tickets = scope.ServiceProvider.GetRequiredService<IMatterBridgeMediaTicketService>();

                var route = await access.ResolveAsync(bridgeUserId, deviceId, cts.Token).ConfigureAwait(false);
                if (route is null)
                {
                    return MediaTicketFailure(correlationId, "NoStream", "This device has no camera media.");
                }

                var lifetime = TimeSpan.FromSeconds(Math.Max(1, options.MediaTicketLifetimeSeconds));
                var ticket = tickets.Issue(
                    new MatterBridgeMediaTicket(deviceId, bridgeUserId, MatterBridgeWellKnownIds.MatterBridge),
                    lifetime);

                return new MatterBridgeMediaTicketResponse(
                    correlationId,
                    Success: true,
                    Ticket: ticket,
                    StreamPath: MatterBridgeWellKnownIds.MediaStreamPath,
                    ExpiresAtUtc: systemClock.UtcNow.Add(lifetime).ToString("O"));
            }
            catch (Exception ex)
            {
                LogMediaTicketFailed(logger, ex, deviceId);
                return MediaTicketFailure(correlationId, "NotVisible", "The bridge identity may not view this device.");
            }
        }

        private static MatterBridgeMediaTicketResponse MediaTicketFailure(string correlationId, string errorCode, string message) =>
            new(correlationId, Success: false, ErrorCode: errorCode, ErrorMessage: message);

        private Task<bool> SendMediaTicketResponseAsync(MatterBridgeMediaTicketResponse response, CancellationToken ct) =>
            SendCommandAsync(
                MatterBridgeCommandKinds.MediaTicketResponse,
                MatterBridgeSessionFrames.CreateMediaTicketResponseCommand(response, Guid.NewGuid()),
                response, ct);

        private Task<bool> SendSnapshotResponseAsync(MatterBridgeSnapshotResponse response, CancellationToken ct) =>
            SendCommandAsync(
                MatterBridgeCommandKinds.SnapshotResponse,
                MatterBridgeSessionFrames.CreateSnapshotResponseCommand(response, Guid.NewGuid()),
                response, ct);

        private bool IsSceneExported(Guid sceneId)
        {
            using (scopes.BeginBackground())
            {
                return generations.TryPin()?.Get<MatterBridgeState>(MatterBridgeReconciler.Type).ExportedScenes.ContainsKey(sceneId) ?? false;
            }
        }

        private async Task HandleSceneActivateAsync(MatterBridgeSceneActivate activate)
        {
            var sw = Stopwatch.StartNew();
            MatterBridgeCommandResponse response;

            if (!Guid.TryParse(activate.SceneId, out var sceneId))
            {
                response = MatterBridgeProjection.ToErrorResponse(
                    activate.CorrelationId, "NotVisible", $"Invalid sceneId '{activate.SceneId}'.", sw.Elapsed.TotalMilliseconds);
            }
            else
            {
                try
                {
                    if (!IsSceneExported(sceneId))
                    {
                        response = MatterBridgeProjection.ToErrorResponse(
                            activate.CorrelationId, "NotVisible", $"Scene '{activate.SceneId}' is not exported to the bridge.", sw.Elapsed.TotalMilliseconds);
                    }
                    else
                    {
                        try
                        {
                            ensureOwner();
                        }
                        catch (OwnershipLostException)
                        {
                            LogSceneActivationDroppedLinkLost(logger, activate.SceneId);
                            return;
                        }

                        RequireSceneControlGrant();
                        using var scope = scopeFactory.CreateScope();
                        var result = await scope.ServiceProvider.GetRequiredService<Reeve.Application.Scenes.ISceneService>()
                            .ActivateSceneAsync(options.BridgeIdentityId!.Value, sceneId, cts.Token)
                            .ConfigureAwait(false);
                        if (result is { DispatchedActionCount: 0, SkippedActions.Count: > 0 })
                        {
                            logger.LogWarning("Matter bridge activation of scene {SceneId} reached no device: {Reason}",
                                sceneId, Reeve.Infrastructure.Automations.Blocks.SceneNotDeliveredException.Describe(sceneId, result.SkippedActions));
                        }
                        response = new MatterBridgeCommandResponse(activate.CorrelationId, Success: true, Status: "Accepted", DurationMs: sw.Elapsed.TotalMilliseconds);
                    }
                }
                catch (Reeve.Application.Scenes.SceneAccessDeniedException ex)
                {
                    logger.LogWarning(
                        "Matter bridge activation of scene {SceneId} was refused: the bridge identity may not access the scene.",
                        sceneId);
                    response = MatterBridgeProjection.ToErrorResponse(
                        activate.CorrelationId, "Rejected", ex.Message, sw.Elapsed.TotalMilliseconds);
                }
                catch (Exception ex)
                {
                    response = MatterBridgeProjection.ToErrorResponse(
                        activate.CorrelationId, "Rejected", ex.Message, sw.Elapsed.TotalMilliseconds);
                }
            }

            await SendCommandAsync(
                MatterBridgeCommandKinds.SceneResponse,
                MatterBridgeSessionFrames.CreateSceneResponseCommand(response, Guid.NewGuid()),
                response, cts.Token).ConfigureAwait(false);
        }

        public async Task RemoveFabricAsync(int fabricIndex, CancellationToken ct)
        {
            if (!LinkActive || await sessionChannel.GetBridgeSessionIdAsync(ct).ConfigureAwait(false) is null)
            {
                throw new InvalidOperationException("The Matter bridge has no live session.");
            }

            var completion = new TaskCompletionSource<MatterBridgeFabricList>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiter = new FabricListWaiter(list => list.Fabrics.All(f => f.FabricIndex != fabricIndex), completion);
            lock (fabricListWaitersLock)
            {
                fabricListWaiters.Add(waiter);
            }

            var request = new MatterBridgeCommissioningRequest("remove-fabric", fabricIndex);
            try
            {
                await SendRequiredCommandAsync(
                    MatterBridgeCommandKinds.CommissioningRequest,
                    MatterBridgeSessionFrames.CreateCommissioningRequestCommand(request),
                    request, ct).ConfigureAwait(false);

                await AwaitConfirmationAsync(completion, "remove-fabric", ct).ConfigureAwait(false);
            }
            finally
            {
                lock (fabricListWaitersLock)
                {
                    fabricListWaiters.Remove(waiter);
                }
            }
        }

        public Task<MatterBridgeCommissioningState?> OpenCommissioningWindowAsync(CancellationToken ct) =>
            RequestAndAwaitStateAsync(
                new MatterBridgeCommissioningRequest("open-window"),
                static state => state.WindowOpen && !string.IsNullOrEmpty(state.QrCodePayload),
                "open-window",
                ct);

        public Task<MatterBridgeCommissioningState?> RotatePairingCodeAsync(CancellationToken ct)
        {
            var beforeCode = LastCommissioningState?.QrCodePayload;
            return RequestAndAwaitStateAsync(
                new MatterBridgeCommissioningRequest("rotate"),
                state => state.WindowOpen
                    && !string.IsNullOrEmpty(state.QrCodePayload)
                    && !string.Equals(state.QrCodePayload, beforeCode, StringComparison.Ordinal),
                "rotate",
                ct);
        }

        private async Task<MatterBridgeCommissioningState?> RequestAndAwaitStateAsync(
            MatterBridgeCommissioningRequest request,
            Func<MatterBridgeCommissioningState, bool> predicate,
            string actionName,
            CancellationToken ct)
        {
            if (!LinkActive)
            {
                throw new InvalidOperationException("The Matter bridge has no live session.");
            }

            var completion = new TaskCompletionSource<MatterBridgeCommissioningState>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiter = new CommissioningWaiter(predicate, completion);
            lock (commissioningWaitersLock)
            {
                commissioningWaiters.Add(waiter);
            }

            try
            {
                await SendRequiredCommandAsync(
                    MatterBridgeCommandKinds.CommissioningRequest,
                    MatterBridgeSessionFrames.CreateCommissioningRequestCommand(request),
                    request, ct).ConfigureAwait(false);

                return await AwaitConfirmationAsync(completion, actionName, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (commissioningWaitersLock)
                {
                    commissioningWaiters.Remove(waiter);
                }
            }
        }

        private async Task<T> AwaitConfirmationAsync<T>(
            TaskCompletionSource<T> completion,
            string actionName,
            CancellationToken ct)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(commissioningReplyTimeoutMs), TimeProvider);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var delay = Task.Delay(Timeout.Infinite, timeoutCts.Token);

            var winner = await Task.WhenAny(completion.Task, delay).ConfigureAwait(false);
            if (winner == completion.Task && completion.Task.IsCompletedSuccessfully)
            {
                return completion.Task.Result;
            }
            ct.ThrowIfCancellationRequested();

            logger.LogWarning(
                "Matter bridge '{Action}' was not confirmed within {TimeoutMs}ms (at {Now:O}); reporting it as unconfirmed.",
                actionName, commissioningReplyTimeoutMs, systemClock.UtcNow);
            throw new MatterBridgeCommandUnconfirmedException(
                $"The Matter bridge did not confirm '{actionName}' within {commissioningReplyTimeoutMs} ms.");
        }

        private void SignalCommissioningWaiters(MatterBridgeCommissioningState state)
        {
            List<CommissioningWaiter>? matched = null;
            lock (commissioningWaitersLock)
            {
                foreach (var waiter in commissioningWaiters)
                {
                    bool isMatch;
                    try { isMatch = waiter.Predicate(state); }
                    catch { isMatch = false; }
                    if (isMatch)
                    {
                        (matched ??= new()).Add(waiter);
                    }
                }
            }
            if (matched is not null)
            {
                foreach (var waiter in matched)
                {
                    waiter.Completion.TrySetResult(state);
                }
            }
        }

        private void SignalFabricListWaiters(MatterBridgeFabricList list)
        {
            List<FabricListWaiter>? matched = null;
            lock (fabricListWaitersLock)
            {
                foreach (var waiter in fabricListWaiters)
                {
                    bool isMatch;
                    try { isMatch = waiter.Predicate(list); }
                    catch { isMatch = false; }
                    if (isMatch)
                    {
                        (matched ??= new()).Add(waiter);
                    }
                }
            }
            if (matched is not null)
            {
                foreach (var waiter in matched)
                {
                    waiter.Completion.TrySetResult(list);
                }
            }
        }

        private async Task<bool> SendCommandAsync<T>(string commandKind, SessionEnvelope command, T payload, CancellationToken ct)
        {
            publishObserverForTest?.Invoke(commandKind, payload);

            return await sessionChannel.SendCommandAsync(command, ct).ConfigureAwait(false);
        }

        private async Task SendRequiredCommandAsync<T>(string commandKind, SessionEnvelope command, T payload, CancellationToken ct)
        {
            publishObserverForTest?.Invoke(commandKind, payload);

            if (!await sessionChannel.SendCommandAsync(command, ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The Matter bridge has no live session.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { liveStateSubscription?.Dispose(); } catch { }
            liveStateSubscription = null;
            try { pressSubscription?.Dispose(); } catch { }
            pressSubscription = null;
            try { typedDeviceStateFeed.UnsubscribeCanonical(stateHandler); } catch { }
            try { deviceEventFeed.Unsubscribe(eventHandler); } catch { }

            List<CommissioningWaiter> pending;
            lock (commissioningWaitersLock)
            {
                pending = commissioningWaiters.ToList();
                commissioningWaiters.Clear();
            }
            foreach (var waiter in pending)
            {
                waiter.Completion.TrySetCanceled();
            }

            List<FabricListWaiter> pendingFabricLists;
            lock (fabricListWaitersLock)
            {
                pendingFabricLists = fabricListWaiters.ToList();
                fabricListWaiters.Clear();
            }
            foreach (var waiter in pendingFabricLists)
            {
                waiter.Completion.TrySetCanceled();
            }

            started = false;
            await cts.CancelAsync().ConfigureAwait(false);
            if (rebuildLoop is not null)
            {
                try { await rebuildLoop.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false); }
                catch (TimeoutException) { }
                catch (OperationCanceledException) { }
            }
            try { await eventSink.DisposeAsync().ConfigureAwait(false); } catch { }
            if (hostServices is IAsyncDisposable hostServicesDisposable)
            {
                try { await hostServicesDisposable.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            cts.Dispose();
        }

        [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge dropped a duplicate copy of a button press for device {DeviceId}.")]
        private static partial void LogDuplicateButtonPress(ILogger logger, Guid deviceId);

        [LoggerMessage(Level = LogLevel.Information, Message = "Matter bridge fabric {Change}: index {Index}, vendor 0x{Vendor:X4}.")]
        private static partial void LogFabricChanged(ILogger logger, string change, int index, int vendor);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge received an unrouted DATA frame with dataKind {DataKind}; dropping.")]
        private static partial void LogUnroutedDataFrame(ILogger logger, string? dataKind);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge stopped while processing an inbound {DataKind} DATA frame.")]
        private static partial void LogInboundFrameStopped(ILogger logger, Exception exception, string? dataKind);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Could not cache the Matter-bridge {Key} projection; other replicas will read a stale value.")]
        private static partial void LogProjectionCacheFailed(ILogger logger, Exception exception, string key);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge dropped a duplicate canonical command (correlationId {CorrelationId}); re-emitting the cached response.")]
        private static partial void LogDuplicateCommandCached(ILogger logger, string correlationId);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge dropped an in-flight duplicate canonical command (correlationId {CorrelationId}); the first apply is still running.")]
        private static partial void LogDuplicateCommandInFlight(ILogger logger, string correlationId);

        [LoggerMessage(Level = LogLevel.Information, Message = "Matter bridge dropped canonical command {CorrelationId}: this replica no longer holds the link.")]
        private static partial void LogCommandDroppedLinkLost(ILogger logger, string correlationId);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge snapshot for device {DeviceId} failed.")]
        private static partial void LogSnapshotFailed(ILogger logger, Exception exception, Guid deviceId);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge media ticket for device {DeviceId} failed.")]
        private static partial void LogMediaTicketFailed(ILogger logger, Exception exception, Guid deviceId);

        [LoggerMessage(Level = LogLevel.Information, Message = "Matter bridge dropped the activation of scene {SceneId}: this replica no longer holds the link.")]
        private static partial void LogSceneActivationDroppedLinkLost(ILogger logger, string sceneId);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Matter bridge integration started (instance '{Instance}', identity {Identity}).")]
    private static partial void LogIntegrationStarted(ILogger logger, string instance, Guid? identity);
}
