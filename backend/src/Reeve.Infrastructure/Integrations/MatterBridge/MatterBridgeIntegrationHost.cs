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
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Link;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal sealed partial class MatterBridgeIntegrationHost : IMatterBridgeIntegrationHost, IMatterBridgeSessionInbound, IAsyncDisposable
{
    private const string NotStartedMessage = "The Matter bridge integration is not started.";

    private readonly IMatterBridgeLinkGate linkGate;
    private readonly MatterBridgeViews views;
    private readonly IConfigView<AccessState> access;
    private readonly MatterBridgeStateSignal stateSignal;
    private readonly IMatterBridgeInboundFrameRelay inboundFrameRelay;
    private readonly ILogger<MatterBridgeIntegrationHost> logger;
    private readonly MatterBridgeLinkSupervisor supervisor;
    private readonly MatterBridgeConfigReconcileLoop configLoop;

    private IDisposable? stateSignalSubscription;

    private IDisposable? inboundFrameSubscription;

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
        IConfigView<MatterBridgeState> matter,
        IConfigView<DeviceState> devices,
        IConfigView<AccessState> access,
        IConfigView<PluginConfig> plugins,
        MatterBridgeStateSignal stateSignal,
        DomainMetrics metrics,
        ILogger<MatterBridgeIntegrationHost> logger,
        ISystemAlertBus? systemAlertBus = null,
        [FromKeyedServices("matter-bridge-reconcile")] TimeProvider? timeProvider = null,
        TimeSpan? configReconcileInterval = null)
    {
        this.linkGate = linkGate;
        this.inboundFrameRelay = inboundFrameRelay;
        this.access = access;
        views = new MatterBridgeViews(matter, devices, plugins);
        this.stateSignal = stateSignal;
        this.logger = logger;
        var time = timeProvider ?? TimeProvider.System;

        var factory = new MatterBridgeLinkFactory(
            new MatterBridgeLinkFactory.Feeds(deviceStateFeed, typedDeviceStateFeed, deviceEventFeed, ownershipIndex),
            new MatterBridgeLinkFactory.Relays(sessionChannel, liveStateRelay, buttonPressRelay, liveStateReader),
            new MatterBridgeLinkFactory.Services(
                serviceScopeFactory, loggerFactory, hostServicesFactory, systemUserResolver, systemClock, metrics, systemAlertBus),
            linkGate,
            views,
            RebuildIfLinkedAsync,
            time,
            logger);
        supervisor = new MatterBridgeLinkSupervisor(linkGate, views, factory.BuildLinkAsync, logger);
        configLoop = new MatterBridgeConfigReconcileLoop(
            supervisor.ReconcilePassAsync, time, configReconcileInterval ?? TimeSpan.FromSeconds(30), logger);
    }


    public ValueTask IngestDataAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default) =>
        supervisor.Link is { } running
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
        supervisor.Link is { } running ? running.IngestDataAsync(envelope, ct).AsTask() : Task.CompletedTask;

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

    internal void AttachLinkForTest(RunningLink running) => supervisor.AttachForTest(running);

    internal RunningLink? LinkForTest => supervisor.Link;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        linkGate.Bind(ct => supervisor.EnterLinkAsync(ct), supervisor.ExitLinkAsync);

        views.Matter.Changed += OnLinkInputChanged;
        views.Devices.Changed += OnExposureInputChanged;
        access.Changed += OnExposureInputChanged;
        stateSignalSubscription = stateSignal.Subscribe(OnLinkInputChanged);

        inboundFrameSubscription = inboundFrameRelay.Subscribe(OnForwardedInboundFrameAsync);

        configLoop.Start();
        return Task.CompletedTask;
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

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (supervisor.IsDisposed)
        {
            return;
        }
        supervisor.MarkStopped();
        await configLoop.StopAsync().ConfigureAwait(false);
        await supervisor.ExitLinkAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task ReloadAsync(CancellationToken ct) => supervisor.ReloadAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (!supervisor.TryMarkDisposed())
        {
            return;
        }
        views.Matter.Changed -= OnLinkInputChanged;
        views.Devices.Changed -= OnExposureInputChanged;
        access.Changed -= OnExposureInputChanged;
        try { stateSignalSubscription?.Dispose(); } catch { }
        try { inboundFrameSubscription?.Dispose(); } catch { }
        supervisor.MarkStopped();
        await configLoop.StopAsync().ConfigureAwait(false);

        await supervisor.ExitLinkAsync(CancellationToken.None).ConfigureAwait(false);
        configLoop.Dispose();
    }

    internal sealed partial class RunningLink : IAsyncDisposable
    {
        private readonly MatterBridgeOptions options;
        internal MatterBridgeOptions Options => options;

        internal PluginGrantTypeState GrantState { get; init; } = PluginGrantTypeState.None;
        private readonly IPluginHostServices hostServices;
        private readonly InfrastructureDeviceEventSink eventSink;
        private readonly InfrastructureDeviceEventFeed deviceEventFeed;
        private readonly ILogger<RunningLink> logger;

        private readonly InfrastructureTypedDeviceStateFeed typedDeviceStateFeed;
        private readonly IMatterBridgeLiveStateRelay liveStateRelay;
        private readonly IMatterBridgeButtonPressRelay pressRelay;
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
            IMatterBridgeLiveStateRelay liveStateRelay,
            IMatterBridgeButtonPressRelay pressRelay,
            IMatterBridgeLiveStateReader liveStateReader,
            MatterBridgeViews views,
            Action ensureOwner,
            Func<bool> isOwner,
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
            this.liveStateRelay = liveStateRelay;
            this.pressRelay = pressRelay;
            this.reconcileExposure = reconcileExposure;
            this.logger = logger;

            var sequence = new MatterBridgeLinkSequence(systemClock);
            sender = new MatterBridgeLinkSender(sessionChannel);
            delivery = new MatterBridgeStateDelivery(() => LinkActive, sender, sequence, logger);
            healer = new MatterBridgeLiveStateHealer(
                () => LinkActive, sessionChannel, liveStateReader, delivery, () => TimeProvider, logger);
            presses = new MatterBridgeButtonPressDelivery(
                () => PressesOpen, isOwner, () => TimeProvider, metrics, delivery, sender, sequence, logger);
            exposure = new MatterBridgeExposureBuilder(
                options, () => GrantState, () => DeviceRead, views, liveStateReader, sequence, delivery);
            commissioning = new MatterBridgeCommissioning(
                () => LinkActive, scopeFactory, systemClock, sessionChannel, sender, cts, () => TimeProvider, logger);
            commands = new MatterBridgeCommandHandler(options, hostServices, ensureOwner, sender, cts, logger);
            camera = new MatterBridgeCameraRequests(options, scopeFactory, systemClock, sender, cts, logger);
            scenes = new MatterBridgeSceneActivation(options, hostServices, scopeFactory, views.Matter, ensureOwner, sender, cts, logger);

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
            liveStateSubscription = liveStateRelay.Subscribe(OnRelayedStateAsync, async token =>
            {
                await reconcileExposure(token).ConfigureAwait(false);
                await HealLiveStateAsync(token).ConfigureAwait(false);
            });

            deviceEventFeed.Subscribe(eventHandler);
            pressSubscription = pressRelay.Subscribe(presses.OnForwardedPressAsync);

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

        public async ValueTask IngestDataAsync(SessionEnvelope envelope, CancellationToken ct = default)
        {
            try
            {
                switch (envelope.DataKind)
                {
                    case MatterBridgeDataKinds.CanonicalCommand:
                        await commands.OnCanonicalCommandFrameAsync(envelope).ConfigureAwait(false);
                        break;
                    case MatterBridgeDataKinds.SceneActivate:
                        await scenes.OnSceneActivateFrameAsync(envelope).ConfigureAwait(false);
                        break;
                    case MatterBridgeDataKinds.SnapshotRequest:
                        await camera.OnSnapshotRequestFrameAsync(envelope).ConfigureAwait(false);
                        break;
                    case MatterBridgeDataKinds.MediaTicketRequest:
                        await camera.OnMediaTicketRequestFrameAsync(envelope).ConfigureAwait(false);
                        break;
                    case MatterBridgeDataKinds.Commissioning:
                        await commissioning.OnCommissioningFrameAsync(envelope).ConfigureAwait(false);
                        break;
                    case MatterBridgeDataKinds.FabricList:
                        await commissioning.OnFabricListFrameAsync(envelope).ConfigureAwait(false);
                        break;
                    case MatterBridgeDataKinds.FabricEvent:
                        commissioning.OnFabricEventFrame(envelope);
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

        [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge stopped while processing an inbound {DataKind} DATA frame.")]
        private static partial void LogInboundFrameStopped(ILogger logger, Exception exception, string? dataKind);
    }
}
