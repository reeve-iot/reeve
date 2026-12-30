using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Link;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal sealed partial class MatterBridgeIntegrationHost : IMatterBridgeIntegrationHost, IMatterBridgeSessionInbound, IAsyncDisposable
{
    private const string NotStartedMessage = "The Matter bridge integration is not started.";

    private readonly IWorkloadSessionRegistry sessions;
    private readonly MatterBridgeConfigViews views;
    private readonly MatterBridgeStateSignal stateSignal;
    private readonly ILogger<MatterBridgeIntegrationHost> logger;
    private readonly TimeProvider time;
    private readonly MatterBridgeLinkSupervisor supervisor;
    private readonly MatterBridgeConfigReconcileLoop configLoop;
    private readonly Lazy<Task> stop;

    private IDisposable? stateSignalSubscription;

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
        IWorkloadSessionRegistry sessions,
        IApplicationWorkloadLocator workloads,
        IMatterBridgeSessionChannel sessionChannel,
        IClusterBus clusterBus,
        IMatterBridgeLiveStateReader liveStateReader,
        IConfigView<MatterBridgeState> bridgeView,
        IConfigView<DeviceState> deviceView,
        IConfigView<AccessState> accessView,
        IConfigView<PluginConfig> pluginView,
        MatterBridgeStateSignal stateSignal,
        DomainMetrics metrics,
        ILogger<MatterBridgeIntegrationHost> logger,
        ISystemAlertBus? systemAlertBus = null,
        [FromKeyedServices("matter-bridge-reconcile")] TimeProvider? timeProvider = null,
        TimeSpan? configReconcileInterval = null)
    {
        this.sessions = sessions;
        views = new MatterBridgeConfigViews(bridgeView, deviceView, accessView, pluginView);
        this.stateSignal = stateSignal;
        this.logger = logger;
        time = timeProvider ?? TimeProvider.System;

        var factory = new MatterBridgeLinkFactory(
            new MatterBridgeLinkFactory.Feeds(deviceStateFeed, typedDeviceStateFeed, deviceEventFeed, ownershipIndex),
            new MatterBridgeLinkFactory.Channels(sessionChannel, clusterBus, liveStateReader),
            new MatterBridgeLinkFactory.Services(
                serviceScopeFactory, loggerFactory, hostServicesFactory, systemUserResolver, systemClock, metrics, systemAlertBus),
            views,
            RebuildIfLinkedAsync,
            time,
            logger);
        supervisor = new MatterBridgeLinkSupervisor(sessions, workloads, views, factory.BuildLinkAsync, time, logger);
        configLoop = new MatterBridgeConfigReconcileLoop(
            supervisor.ReconcilePassAsync, time, configReconcileInterval ?? TimeSpan.FromSeconds(30), logger);
        stop = new Lazy<Task>(StopOnceAsync);
    }

    public async ValueTask IngestDataAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default)
    {
        var receivedAt = time.GetTimestamp();
        if (await supervisor.LinkForFrameAsync(cancellationToken).ConfigureAwait(false) is { } running)
        {
            await running.IngestDataAsync(envelope, receivedAt).ConfigureAwait(false);
            return;
        }

        logger.LogWarning(
            "Matter bridge DROPPED an inbound {DataKind} DATA frame (messageId {MessageId}): the bridge is connected to this replica, but its link is not running.",
            envelope.DataKind, envelope.MessageId);
    }

    public bool LinkRunning => supervisor.Link is not null;

    public MatterBridgeCommissioningState? LastCommissioningState => supervisor.Link?.LastCommissioningState;

    public MatterBridgeFabricList? LastFabricList => supervisor.Link?.LastFabricList;

    public Task ResyncExposureAsync(CancellationToken ct)
    {
        var running = supervisor.Link
            ?? throw new InvalidOperationException(NotStartedMessage);
        running.RequestRebuild();
        return Task.CompletedTask;
    }

    private Task RebuildIfLinkedAsync(CancellationToken ct)
    {
        supervisor.Link?.RequestRebuild();
        return Task.CompletedTask;
    }

    public async Task RemoveFabricAsync(int fabricIndex, CancellationToken ct)
    {
        var running = supervisor.Link
            ?? throw new InvalidOperationException(NotStartedMessage);
        await running.RemoveFabricAsync(fabricIndex, ct).ConfigureAwait(false);
    }

    public async Task<MatterBridgeCommissioningState?> OpenCommissioningWindowAsync(CancellationToken ct)
    {
        var running = supervisor.Link
            ?? throw new InvalidOperationException(NotStartedMessage);
        return await running.OpenCommissioningWindowAsync(ct).ConfigureAwait(false);
    }

    public async Task<MatterBridgeCommissioningState?> RotatePairingCodeAsync(CancellationToken ct)
    {
        var running = supervisor.Link
            ?? throw new InvalidOperationException(NotStartedMessage);
        return await running.RotatePairingCodeAsync(ct).ConfigureAwait(false);
    }

    internal void AttachLinkForTest(RunningLink running, WorkloadSessionInfo session) => supervisor.AttachForTest(running, session);

    internal RunningLink? LinkForTest => supervisor.Link;

    internal Task SessionChangesAppliedForTest => supervisor.SessionChangesApplied;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.LocalSessionOpened += OnLocalSessionOpened;
        sessions.LocalSessionClosed += OnLocalSessionClosed;
        views.Bridge.Changed += OnLinkInputChanged;
        views.Devices.Changed += OnExposureInputChanged;
        views.Access.Changed += OnExposureInputChanged;
        stateSignalSubscription = stateSignal.Subscribe(OnLinkInputChanged);

        configLoop.Start();
        return Task.CompletedTask;
    }

    private void OnLocalSessionOpened(WorkloadSessionInfo session)
    {
        supervisor.SessionOpened(session);
        configLoop.Wake();
    }

    private void OnLocalSessionClosed(WorkloadSessionInfo session)
    {
        supervisor.SessionClosed(session);
        configLoop.Wake();
    }

    private void OnExposureInputChanged() => supervisor.Link?.OnExposureInputChanged();

    private void OnLinkInputChanged()
    {
        configLoop.Wake();
        OnExposureInputChanged();
    }

    public void OnBridgeSessionOpened()
    {
        if (supervisor.Link is not { } running) return;
        running.ResetContentDedupBaseline();
        running.HealOnSessionOpened();
    }

    public Task StopAsync(CancellationToken cancellationToken) => stop.Value;

    private async Task StopOnceAsync()
    {
        sessions.LocalSessionOpened -= OnLocalSessionOpened;
        sessions.LocalSessionClosed -= OnLocalSessionClosed;
        views.Bridge.Changed -= OnLinkInputChanged;
        views.Devices.Changed -= OnExposureInputChanged;
        views.Access.Changed -= OnExposureInputChanged;
        stateSignalSubscription?.Dispose();
        await configLoop.StopAsync().ConfigureAwait(false);
        await supervisor.StopAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await stop.Value.ConfigureAwait(false);
        configLoop.Dispose();
    }

    internal sealed partial class RunningLink : IAsyncDisposable
    {
        private const string BusyReason = "Busy";
        private const string BusyMessage = "Too many requests are already waiting for this device or scene. Nothing ran.";

        private readonly MatterBridgeOptions options;
        internal MatterBridgeOptions Options => options;

        internal PluginGrantTypeState GrantState { get; init; } = PluginGrantTypeState.None;
        private readonly IPluginHostServices hostServices;
        private readonly InfrastructureDeviceEventSink eventSink;
        private readonly InfrastructureDeviceEventFeed deviceEventFeed;
        private readonly ILogger<RunningLink> logger;

        private readonly InfrastructureTypedDeviceStateFeed typedDeviceStateFeed;
        private readonly IClusterBus clusterBus;
        private int disposed;
        private readonly Func<CancellationToken, Task> reconcileExposure;
        private readonly InfrastructureTypedDeviceStateFeed.CanonicalStateHandler stateHandler;
        private readonly Func<DeviceEventSnapshot, CancellationToken, Task> eventHandler;
        private IDisposable? liveStateSubscription;
        private IDisposable? pressSubscription;

        private readonly CancellationTokenSource cts = new();

        private readonly MatterBridgeLinkSender sender;
        private readonly MatterBridgeStateDelivery delivery;
        private readonly MatterBridgeLiveStateHealer healer;
        private readonly MatterBridgeButtonPressDelivery presses;
        private readonly MatterBridgeExposureBuilder exposure;
        private readonly MatterBridgeCommissioning commissioning;
        private readonly MatterBridgeCommandHandler commands;
        private readonly MatterBridgeCameraRequests camera;
        private readonly MatterBridgeSceneActivation scenes;
        private readonly MatterBridgeRequestLanes lanes = new();

        internal IReadOnlyDictionary<Guid, DeviceType> ExposedVisibleDevicesForTest => delivery.ExposedVisibleDevices;

        internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

        internal TimeSpan PeriodicRebuildInterval { get; init; } = TimeSpan.FromSeconds(25);

        internal TimeSpan ForcedResyncInterval { get; init; } = TimeSpan.FromMinutes(10);

        private readonly SemaphoreSlim rebuildSignal = new(0, 1);
        private int rebuildRequested;
        private int resendRequested;
        private volatile string? sentExposure;
        private long sentExposureAt;
        private Task? rebuildLoop;
        private bool started;

        public MatterBridgeCommissioningState? LastCommissioningState => commissioning.LastCommissioningState;
        public MatterBridgeFabricList? LastFabricList => commissioning.LastFabricList;

        public RunningLink(
            MatterBridgeOptions options,
            IPluginHostServices hostServices,
            IServiceScopeFactory scopeFactory,
            ISystemClock systemClock,
            InfrastructureDeviceEventSink eventSink,
            InfrastructureDeviceEventFeed deviceEventFeed,
            InfrastructureTypedDeviceStateFeed typedDeviceStateFeed,
            IClusterBus clusterBus,
            IMatterBridgeLiveStateReader liveStateReader,
            MatterBridgeConfigViews views,
            DomainMetrics metrics,
            Func<CancellationToken, Task> reconcileExposure,
            IMatterBridgeSessionChannel sessionChannel,
            ILogger<RunningLink> logger)
        {
            this.options = options;
            this.hostServices = hostServices;
            this.eventSink = eventSink;
            this.deviceEventFeed = deviceEventFeed;
            this.typedDeviceStateFeed = typedDeviceStateFeed;
            this.clusterBus = clusterBus;
            this.reconcileExposure = reconcileExposure;
            this.logger = logger;

            var sequence = new MatterBridgeLinkSequence(systemClock);
            sender = new MatterBridgeLinkSender(sessionChannel);
            delivery = new MatterBridgeStateDelivery(() => LinkActive, sender, sequence, logger);
            healer = new MatterBridgeLiveStateHealer(
                () => LinkActive, sessionChannel, liveStateReader, delivery, () => TimeProvider, logger);
            presses = new MatterBridgeButtonPressDelivery(
                () => PressesOpen, () => TimeProvider, metrics, delivery, sender, sequence, logger);
            exposure = new MatterBridgeExposureBuilder(
                options, () => GrantState, () => DeviceRead, views, liveStateReader, sequence, delivery);
            commissioning = new MatterBridgeCommissioning(
                () => LinkActive, scopeFactory, systemClock, sessionChannel, sender, cts, () => TimeProvider, logger);
            commands = new MatterBridgeCommandHandler(options, hostServices, sender, () => TimeProvider, logger);
            camera = new MatterBridgeCameraRequests(options, scopeFactory, systemClock, sender, cts, logger);
            scenes = new MatterBridgeSceneActivation(
                options, hostServices, scopeFactory, views.Bridge, sender, () => TimeProvider, logger);

            stateHandler = HandleTypedStateAsync;
            eventHandler = presses.HandleDeviceEventAsync;
        }

        internal string Instance => options.InstanceId;

        private IDeviceReadAccess DeviceRead =>
            hostServices.TryGet<IDeviceReadAccess>()
                ?? throw new InvalidOperationException("Matter bridge requires the 'devices.read' capability.");

        public Task StartAsync(CancellationToken ct)
        {
            typedDeviceStateFeed.SubscribeCanonical(stateHandler);
            liveStateSubscription = clusterBus.Subscribe<MatterBridgeLiveState>(ClusterChannels.MatterBridgeLiveState, OnRelayedStateAsync, async token =>
            {
                await reconcileExposure(token).ConfigureAwait(false);
                await HealLiveStateAsync(token).ConfigureAwait(false);
            });

            deviceEventFeed.Subscribe(eventHandler);
            pressSubscription = clusterBus.Subscribe<MatterBridgeButtonPress>(
                ClusterChannels.MatterBridgeButtonPress, presses.OnForwardedPressAsync);

            started = true;

            Volatile.Write(ref rebuildRequested, 1);
            using (ExecutionContext.SuppressFlow())
            {
                rebuildLoop = Task.Run(() => RunRebuildLoopAsync(cts.Token), cts.Token);
            }
            return Task.CompletedTask;
        }

        internal Task HealLiveStateAsync(CancellationToken ct, bool force = false) => healer.HealAsync(force, ct);

        internal void RequestRebuild()
        {
            Volatile.Write(ref resendRequested, 1);
            OnExposureInputChanged();
        }

        internal void OnExposureInputChanged()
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
            healer.StartForcedResyncClock();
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
                var resend = Interlocked.Exchange(ref resendRequested, 0) != 0
                    || periodic
                    || TimeProvider.GetElapsedTime(sentExposureAt) >= PeriodicRebuildInterval;
                rebuildSignal.Wait(0);
                try
                {
                    var installed = await RebuildOnceAsync(token, resend).ConfigureAwait(false);
                    if (installed && initialHealPending)
                    {
                        initialHealPending = false;
                        await HealLiveStateAsync(token, force: true).ConfigureAwait(false);
                    }
                    else if (periodic)
                    {
                        await HealLiveStateAsync(token, force: healer.ForcedResyncDue(ForcedResyncInterval)).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Matter bridge exposure rebuild failed; the next request or tick retries.");
                }
            }
        }

        internal async Task<bool> RebuildOnceAsync(CancellationToken ct, bool resend = true)
        {
            if (!LinkActive) return false;
            var snapshot = await exposure.BuildAndInstallAsync(ct).ConfigureAwait(false);
            if (snapshot is null) return false;
            var content = JsonSerializer.Serialize(snapshot with { Revision = 0, SequenceNumber = null });
            if (!resend && content == sentExposure) return true;
            sentExposure = null;
            var sent = await sender.SendCommandAsync(
                MatterBridgeCommandKinds.ExposeSnapshot,
                MatterBridgeSessionFrames.CreateExposeSnapshotCommand(snapshot),
                snapshot, ct).ConfigureAwait(false);
            if (sent)
            {
                sentExposure = content;
                sentExposureAt = TimeProvider.GetTimestamp();
            }

            ResetContentDedupBaseline();
            return true;
        }

        internal void ResetContentDedupBaseline() => delivery.ResetContentDedupBaseline();

        internal void HealOnSessionOpened()
        {
            if (Volatile.Read(ref disposed) != 0) return;
            sentExposure = null;
            try
            {
                var token = cts.Token;
                _ = UnflowedStart.Run(() => HealLiveStateAsync(token, force: true));
            }
            catch (ObjectDisposedException) { }
        }

        internal int CompletedHealPassCount => healer.CompletedHealPassCount;

        internal Task WaitForHealIdleForTestAsync() => healer.WaitForIdleAsync();

        private bool LinkActive => started || sender.ObservedForTest;

        private bool PressesOpen => LinkActive && Volatile.Read(ref disposed) == 0;

        private Task<bool> HandleTypedStateAsync(
            TypedDeviceSnapshot snapshot,
            IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
            InfrastructureTypedDeviceStateFeed.CanonicalStateStamp stamp,
            CancellationToken ct) => delivery.HandleLiveStateAsync(new MatterBridgeLiveState(
                snapshot.LogicalDeviceId, stamp.SourceId, stamp.Version, snapshot.Online, snapshot.CapturedAtUtc, canonicalState), ct);

        private Task OnRelayedStateAsync(MatterBridgeLiveState state, CancellationToken ct) =>
            delivery.HandleLiveStateAsync(state, ct);

        internal MatterBridgeStateMessage BuildStateMessage(MatterBridgeLiveState state) => delivery.BuildStateMessage(state);

        public ValueTask IngestDataAsync(SessionEnvelope envelope, long? receivedAt = null) =>
            new(RouteAsync(envelope, receivedAt ?? TimeProvider.GetTimestamp()));

        private Task RouteAsync(SessionEnvelope envelope, long receivedAt)
        {
            switch (envelope.DataKind)
            {
                case MatterBridgeDataKinds.CanonicalCommand
                    when MatterBridgeSessionFrames.TryReadCanonicalCommand(envelope) is { IsSuccess: true, Payload: { } command }:
                    return QueueAsync(envelope, $"device:{command.LogicalDeviceId}",
                        () => commands.HandleAsync(command, receivedAt),
                        () => commands.RefuseAsync(command, BusyReason, BusyMessage));
                case MatterBridgeDataKinds.SceneActivate
                    when MatterBridgeSessionFrames.TryReadSceneActivate(envelope) is { IsSuccess: true, Payload: { } activate }:
                    return QueueAsync(envelope, $"scene:{activate.SceneId}",
                        () => scenes.HandleAsync(activate),
                        () => scenes.RefuseAsync(activate, BusyReason, BusyMessage));
                case MatterBridgeDataKinds.SnapshotRequest
                    when MatterBridgeSessionFrames.TryReadSnapshotRequest(envelope) is { IsSuccess: true, Payload: { } picture }:
                    return QueueAsync(envelope, $"picture:{picture.LogicalDeviceId}",
                        () => camera.HandleAsync(picture),
                        () => camera.RefuseAsync(picture, BusyReason, BusyMessage));
                case MatterBridgeDataKinds.MediaTicketRequest
                    when MatterBridgeSessionFrames.TryReadMediaTicketRequest(envelope) is { IsSuccess: true, Payload: { } ticket }:
                    return QueueAsync(envelope, $"ticket:{ticket.LogicalDeviceId}",
                        () => camera.HandleAsync(ticket),
                        () => camera.RefuseAsync(ticket, BusyReason, BusyMessage));
                case MatterBridgeDataKinds.Commissioning:
                    return QueueAsync(envelope, "commissioning",
                        () => commissioning.OnCommissioningFrameAsync(envelope), () => DropAsync(envelope));
                case MatterBridgeDataKinds.FabricList:
                    return QueueAsync(envelope, "fabrics",
                        () => commissioning.OnFabricListFrameAsync(envelope), () => DropAsync(envelope));
                case MatterBridgeDataKinds.FabricEvent:
                    commissioning.OnFabricEventFrame(envelope);
                    return Task.CompletedTask;
                case MatterBridgeDataKinds.CanonicalCommand:
                case MatterBridgeDataKinds.SceneActivate:
                case MatterBridgeDataKinds.SnapshotRequest:
                case MatterBridgeDataKinds.MediaTicketRequest:
                    return Task.CompletedTask;
                default:
                    LogUnroutedDataFrame(logger, envelope.DataKind);
                    return Task.CompletedTask;
            }
        }

        private Task QueueAsync(SessionEnvelope envelope, string lane, Func<Task> handle, Func<Task> refuse) =>
            lanes.TryEnqueue(lane, () => ProcessAsync(envelope, handle)) ? Task.CompletedTask : ProcessAsync(envelope, refuse);

        private Task DropAsync(SessionEnvelope envelope)
        {
            LogInboundFrameDropped(logger, envelope.DataKind, MatterBridgeRequestLanes.MaxWaiting);
            return Task.CompletedTask;
        }

        private async Task ProcessAsync(SessionEnvelope envelope, Func<Task> process)
        {
            if (cts.IsCancellationRequested)
            {
                LogInboundFrameNotStarted(logger, envelope.DataKind);
                return;
            }

            try
            {
                await process().ConfigureAwait(false);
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

        internal async ValueTask IngestDataForTestAsync<T>(string dataKind, T record)
        {
            await IngestDataAsync(SessionProtocol.CreateData(record, dataKind)).ConfigureAwait(false);
            await WaitForRequestsIdleForTestAsync().ConfigureAwait(false);
        }

        internal Task WaitForRequestsIdleForTestAsync() => lanes.WaitForIdleForTestAsync();

        internal void SetPublishObserverForTest(Action<string, object?> observer) => sender.SetPublishObserverForTest(observer);

        internal bool RebuildRequestedForTest => Volatile.Read(ref rebuildRequested) == 1;

        internal void SetCommissioningReplyTimeoutForTest(int milliseconds) => commissioning.SetCommissioningReplyTimeoutForTest(milliseconds);

        internal void PushFabricListForTest(MatterBridgeFabricList list) => commissioning.PushFabricList(list);

        internal void PushCommissioningStateForTest(MatterBridgeCommissioningState state) => commissioning.PushCommissioningState(state);

        internal async Task<bool> RefreshExposureGateForTestAsync(CancellationToken ct) =>
            await exposure.BuildAndInstallAsync(ct).ConfigureAwait(false) is not null;

        internal Task PushStateForTestAsync(
            TypedDeviceSnapshot snapshot,
            IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
            InfrastructureTypedDeviceStateFeed.CanonicalStateStamp stamp,
            CancellationToken ct) =>
            HandleTypedStateAsync(snapshot, canonicalState, stamp, ct);

        internal Task PushEventForTestAsync(DeviceEventSnapshot snapshot, CancellationToken ct) =>
            presses.HandleDeviceEventAsync(snapshot, ct);

        internal Task PushForwardedPressForTestAsync(MatterBridgeButtonPress press, CancellationToken ct) =>
            presses.OnForwardedPressAsync(press, ct);

        internal async Task<MatterBridgeExposeSnapshot> BuildAndStampSnapshotForTestAsync(CancellationToken ct) =>
            await exposure.BuildAndInstallAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The build installed nothing.");

        public Task RemoveFabricAsync(int fabricIndex, CancellationToken ct) => commissioning.RemoveFabricAsync(fabricIndex, ct);

        public Task<MatterBridgeCommissioningState?> OpenCommissioningWindowAsync(CancellationToken ct) =>
            commissioning.OpenCommissioningWindowAsync(ct);

        public Task<MatterBridgeCommissioningState?> RotatePairingCodeAsync(CancellationToken ct) =>
            commissioning.RotatePairingCodeAsync(ct);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { liveStateSubscription?.Dispose(); } catch { }
            liveStateSubscription = null;
            try { pressSubscription?.Dispose(); } catch { }
            pressSubscription = null;
            try { typedDeviceStateFeed.UnsubscribeCanonical(stateHandler); } catch { }
            try { deviceEventFeed.Unsubscribe(eventHandler); } catch { }

            commissioning.CancelPendingWaiters();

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

        [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge received an unrouted DATA frame with dataKind {DataKind}; dropping.")]
        private static partial void LogUnroutedDataFrame(ILogger logger, string? dataKind);

        [LoggerMessage(Level = LogLevel.Information, Message = "Matter bridge stopped before it processed an inbound {DataKind} DATA frame; nothing ran.")]
        private static partial void LogInboundFrameNotStarted(ILogger logger, string? dataKind);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Matter bridge dropped an inbound {DataKind} DATA frame: {Waiting} are already waiting.")]
        private static partial void LogInboundFrameDropped(ILogger logger, string? dataKind, int waiting);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge stopped while processing an inbound {DataKind} DATA frame.")]
        private static partial void LogInboundFrameStopped(ILogger logger, Exception exception, string? dataKind);
    }
}
