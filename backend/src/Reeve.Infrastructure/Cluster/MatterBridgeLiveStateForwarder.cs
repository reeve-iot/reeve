using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Cluster;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Cluster;

public sealed partial class MatterBridgeLiveStateForwarder : IHostedService, IAsyncDisposable
{
    private static readonly PluginManifestPermissions ReadPermissions = new(
        Codes: [PluginPermissions.DevicesRead], RequiredCodes: [], DeviceTypeNames: [], Hosts: []);
    private static readonly TimeSpan HolderRefreshInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ExposureSafetyRefreshInterval = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PressForwardBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan EarlyHolderAskInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PressWarningInterval = TimeSpan.FromSeconds(30);
    private const int PressQueueCapacity = 64;
    private readonly InfrastructureTypedDeviceStateFeed typedFeed;
    private readonly InfrastructureDeviceEventFeed eventFeed;
    private readonly IMatterBridgeLiveStateRelay relay;
    private readonly IMatterBridgeButtonPressRelay pressRelay;
    private readonly ReplicaProcessIdentity replicaIdentity;
    private readonly DomainMetrics metrics;
    private readonly IMatterBridgeLinkGate linkGate;
    private readonly IMatterBridgeIntegrationHost integrationHost;
    private readonly IMatterBridgeLinkClient linkClient;
    private readonly IClusterGenerations generations;
    private readonly IClusterScopeAccessor scopes;
    private readonly MatterBridgeStateSignal stateSignal;
    private readonly IPluginHostServicesFactory hostServicesFactory;
    private readonly IPluginSystemUserResolver systemUserResolver;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<MatterBridgeLiveStateForwarder> logger;
    [SingleNodeState("Latest-wins outbox local to this publisher; only MatterBridgeLiveState messages cross replicas.")]
    private readonly ConcurrentDictionary<Guid, MatterBridgeLiveState> outbox = new();
    [SingleNodeState("FIFO of presses ingested here and waiting to be forwarded to the link holder; only MatterBridgeButtonPress messages cross replicas.")]
    private readonly Queue<QueuedPress> presses = new();
    private readonly object pressLock = new();
    private readonly SemaphoreSlim pressSignal = new(0, 1);
    private readonly Func<DeviceEventSnapshot, CancellationToken, Task> eventHandler;
    private readonly SemaphoreSlim signal = new(0, 1);
    private readonly CancellationTokenSource stop = new();
    private volatile HashSet<Guid> exposed = new HashSet<Guid>();
    private volatile HashSet<Guid> exposedSceneControllers = new HashSet<Guid>();
    private volatile LinkHolder holder = LinkHolder.None;
    private IDisposable? stateSubscription;
    private Task? loop;
    private Task? pressLoop;
    private int stopped;
    private int earlyHolderAskRequested;
    private long earlyHolderAskNotBefore;
    private long pressWarningNotBefore;
    private int exposureRefreshRequested;
    private int delayWaitCreations;
    private int signalWaitCreations;
    private int passRequests;
    private ParkedPass? parked;
    private int pressRequests;
    private int pressPassesHandled;

    internal int DelayWaitCreations => Volatile.Read(ref delayWaitCreations);
    internal int SignalWaitCreations => Volatile.Read(ref signalWaitCreations);
    internal int ParkedPassRequest =>
        Volatile.Read(ref parked) is { SignalWait.IsCompleted: false, DelayWait.IsCompleted: false } pass ? pass.RequestsSeen : -1;
    internal int PressPassesHandled => Volatile.Read(ref pressPassesHandled);

    internal int RequestPass()
    {
        var requested = Interlocked.Increment(ref passRequests);
        Signal();
        return requested;
    }

    internal int RequestPressPass()
    {
        var requested = Interlocked.Increment(ref pressRequests);
        SignalPress();
        return requested;
    }

    public MatterBridgeLiveStateForwarder(
        InfrastructureTypedDeviceStateFeed typedFeed,
        InfrastructureDeviceEventFeed eventFeed,
        IMatterBridgeLiveStateRelay relay,
        IMatterBridgeButtonPressRelay pressRelay,
        ReplicaProcessIdentity replicaIdentity,
        DomainMetrics metrics,
        IMatterBridgeLinkGate linkGate,
        IMatterBridgeIntegrationHost integrationHost,
        IMatterBridgeLinkClient linkClient,
        IClusterGenerations generations,
        IClusterScopeAccessor scopes,
        MatterBridgeStateSignal stateSignal,
        IPluginHostServicesFactory hostServicesFactory,
        IPluginSystemUserResolver systemUserResolver,
        TimeProvider timeProvider,
        ILogger<MatterBridgeLiveStateForwarder> logger)
    {
        this.typedFeed = typedFeed;
        this.eventFeed = eventFeed;
        this.relay = relay;
        this.pressRelay = pressRelay;
        this.replicaIdentity = replicaIdentity;
        this.metrics = metrics;
        this.linkGate = linkGate;
        this.integrationHost = integrationHost;
        this.linkClient = linkClient;
        this.generations = generations;
        this.scopes = scopes;
        this.stateSignal = stateSignal;
        this.hostServicesFactory = hostServicesFactory;
        this.systemUserResolver = systemUserResolver;
        this.timeProvider = timeProvider;
        this.logger = logger;
        eventHandler = OnDeviceEvent;
    }

    private sealed record ParkedPass(int RequestsSeen, Task SignalWait, Task DelayWait);

    private readonly record struct QueuedPress(Guid LogicalDeviceId, int ButtonIndex, DateTimeOffset OccurredAtUtc, string DedupKey, long EnqueuedAt);

    private enum LinkHolder
    {
        None,
        Here,
        Elsewhere,
    }

    private bool HeldHere => linkGate.IsOwner && integrationHost.LinkRunning;

    private bool HolderMayBeElsewhere => holder == LinkHolder.Elsewhere && !HeldHere;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        typedFeed.SubscribeCanonical(OnState);
        eventFeed.Subscribe(eventHandler);
        stateSubscription = stateSignal.Subscribe(RequestExposureRefresh);
        loop = Task.Run(() => DrainAsync(stop.Token), CancellationToken.None);
        pressLoop = Task.Run(() => DrainPressesAsync(stop.Token), CancellationToken.None);
        Signal();
        return Task.CompletedTask;
    }

    private void RequestExposureRefresh()
    {
        try
        {
            if (!HolderMayBeElsewhere) return;
            Interlocked.Exchange(ref exposureRefreshRequested, 1);
            Signal();
        }
        catch (Exception ex) { logger.LogWarning(ex, "Matter live-state exposure refresh hint failed; cached values remain active."); }
    }

    private Task OnState(TypedDeviceSnapshot snapshot, IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state,
        InfrastructureTypedDeviceStateFeed.CanonicalStateStamp stamp, CancellationToken ct)
    {
        if (Volatile.Read(ref stopped) != 0
            || !Enum.TryParse<DeviceType>(snapshot.DeviceType, ignoreCase: false, out var type)
            || !MatterBridgeProjection.IsEligibleType(type, exposeCoordinators: true)
            || !exposed.Contains(snapshot.LogicalDeviceId)
            || !HolderMayBeElsewhere)
            return Task.CompletedTask;
        var forwarded = new MatterBridgeLiveState(snapshot.LogicalDeviceId, stamp.SourceId, stamp.Version, snapshot.Online, snapshot.CapturedAtUtc, state);
        outbox.AddOrUpdate(snapshot.LogicalDeviceId, forwarded,
            (_, current) => current.SourceId == forwarded.SourceId && current.StateVersion > forwarded.StateVersion ? current : forwarded);
        Signal();
        return Task.CompletedTask;
    }

    private Task OnDeviceEvent(DeviceEventSnapshot snapshot, CancellationToken ct)
    {
        if (Volatile.Read(ref stopped) != 0 || snapshot.Payload.ButtonIndex is not int buttonIndex || HeldHere) return Task.CompletedTask;
        if (holder == LinkHolder.None)
        {
            RequestEarlyHolderAsk();
            return Task.CompletedTask;
        }
        if (!HolderMayBeElsewhere || !exposedSceneControllers.Contains(snapshot.LogicalDeviceId)) return Task.CompletedTask;

        var queued = new QueuedPress(snapshot.LogicalDeviceId, buttonIndex, snapshot.OccurredAtUtc, FireDedupKey.ForEventFire(snapshot), timeProvider.GetTimestamp());
        var evicted = false;
        lock (pressLock)
        {
            if (presses.Count >= PressQueueCapacity)
            {
                presses.Dequeue();
                evicted = true;
            }
            presses.Enqueue(queued);
        }
        if (evicted)
        {
            metrics.RecordMatterBridgeButtonPress("queue_full");
            WarnPressDropped();
        }
        SignalPress();
        return Task.CompletedTask;
    }

    private void RequestEarlyHolderAsk()
    {
        var now = timeProvider.GetTimestamp();
        var notBefore = Interlocked.Read(ref earlyHolderAskNotBefore);
        if (now < notBefore || Interlocked.CompareExchange(ref earlyHolderAskNotBefore, now + TicksOf(EarlyHolderAskInterval), notBefore) != notBefore) return;
        Interlocked.Exchange(ref earlyHolderAskRequested, 1);
        Signal();
    }

    private void WarnPressDropped()
    {
        var now = timeProvider.GetTimestamp();
        var notBefore = Interlocked.Read(ref pressWarningNotBefore);
        if (now < notBefore || Interlocked.CompareExchange(ref pressWarningNotBefore, now + TicksOf(PressWarningInterval), notBefore) != notBefore) return;
        logger.LogWarning("The Matter bridge button press queue is full; the oldest queued presses are being dropped.");
    }

    private long TicksOf(TimeSpan interval) => (long)(interval.Ticks * ((double)timeProvider.TimestampFrequency / TimeSpan.TicksPerSecond));

    private async Task DrainPressesAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await pressSignal.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            var requestsSeen = Volatile.Read(ref pressRequests);
            while (!ct.IsCancellationRequested && TryDequeuePress(out var press))
            {
                try { await ForwardPressAsync(press, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    LogButtonPressForwardFailed(logger, ex, press.LogicalDeviceId);
                }
            }
            Volatile.Write(ref pressPassesHandled, requestsSeen);
        }
    }

    private bool TryDequeuePress(out QueuedPress press)
    {
        lock (pressLock) return presses.TryDequeue(out press);
    }

    private async Task ForwardPressAsync(QueuedPress press, CancellationToken ct)
    {
        if (timeProvider.GetElapsedTime(press.EnqueuedAt) > PressForwardBudget)
        {
            metrics.RecordMatterBridgeButtonPress("stale");
            LogButtonPressDropped(logger, press.LogicalDeviceId);
            return;
        }
        if (!HolderMayBeElsewhere || !exposedSceneControllers.Contains(press.LogicalDeviceId))
        {
            metrics.RecordMatterBridgeButtonPress("dropped");
            return;
        }
        var delivered = await pressRelay.TryPublishAsync(
            new MatterBridgeButtonPress(press.LogicalDeviceId, press.ButtonIndex, press.OccurredAtUtc, press.DedupKey, replicaIdentity.Local.ProcessId), ct)
            .ConfigureAwait(false);
        metrics.RecordMatterBridgeButtonPress(delivered ? "forwarded" : "no_receiver");
        if (!delivered)
            LogButtonPressNoSubscriber(logger, press.LogicalDeviceId);
    }

    private async Task DrainAsync(CancellationToken ct)
    {
        var nextHolderRefresh = timeProvider.GetTimestamp();
        var nextHolderAsk = nextHolderRefresh;
        var nextExposureRefresh = long.MaxValue;
        Task? signalWait = null;
        while (!ct.IsCancellationRequested)
        {
            var requestsSeen = Volatile.Read(ref passRequests);
            var now = timeProvider.GetTimestamp();
            if (Interlocked.Exchange(ref earlyHolderAskRequested, 0) != 0 && !HeldHere)
            {
                nextHolderRefresh = now;
                nextHolderAsk = now;
            }
            if (now >= nextHolderRefresh)
            {
                try
                {
                    var previous = holder;
                    if (HeldHere)
                    {
                        holder = LinkHolder.Here;
                        nextHolderAsk = now;
                    }
                    else if (previous == LinkHolder.Here || now >= nextHolderAsk)
                    {
                        var answer = await linkClient.FindHolderAsync(ct).ConfigureAwait(false);
                        holder = answer.Kind switch
                        {
                            MatterBridgeHolderKind.None => LinkHolder.None,
                            MatterBridgeHolderKind.Here => LinkHolder.Here,
                            _ => LinkHolder.Elsewhere,
                        };
                        nextHolderAsk = DeadlineAfter(
                            answer.Kind == MatterBridgeHolderKind.Undetermined ? HolderRefreshInterval : ExposureSafetyRefreshInterval);
                    }

                    if (holder != LinkHolder.Elsewhere)
                    {
                        exposed = new HashSet<Guid>();
                        exposedSceneControllers = new HashSet<Guid>();
                        outbox.Clear();
                        Interlocked.Exchange(ref exposureRefreshRequested, 0);
                        nextExposureRefresh = long.MaxValue;
                    }
                    else if (previous != LinkHolder.Elsewhere)
                    {
                        Interlocked.Exchange(ref exposureRefreshRequested, 1);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogWarning(ex, "Matter live-state forwarder refresh failed; cached values remain active."); }
                nextHolderRefresh = DeadlineAfter(HolderRefreshInterval);
            }

            if (HolderMayBeElsewhere
                && (Interlocked.Exchange(ref exposureRefreshRequested, 0) != 0 || timeProvider.GetTimestamp() >= nextExposureRefresh))
            {
                try
                {
                    var refreshed = await RefreshExposureAsync(ct).ConfigureAwait(false);
                    nextExposureRefresh = DeadlineAfter(refreshed ? ExposureSafetyRefreshInterval : HolderRefreshInterval);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    nextExposureRefresh = DeadlineAfter(HolderRefreshInterval);
                    logger.LogWarning(ex, "Matter live-state exposure refresh failed; cached values remain active.");
                }
            }

            var worked = false;
            var publishFailed = false;
            foreach (var (id, state) in outbox)
            {
                worked = true;
                if (!HolderMayBeElsewhere || !exposed.Contains(id))
                {
                    if (outbox.TryGetValue(id, out var current) && ReferenceEquals(current, state)) outbox.TryRemove(id, out _);
                    continue;
                }
                try
                {
                    await relay.TryPublishAsync(state, ct).ConfigureAwait(false);
                    if (outbox.TryGetValue(id, out var current) && ReferenceEquals(current, state)) outbox.TryRemove(id, out _);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    publishFailed = true;
                    if (outbox.TryGetValue(id, out var current) && ReferenceEquals(current, state)) outbox.TryRemove(id, out _);
                    logger.LogWarning(ex, "Matter live-state publish failed for device {DeviceId}; the owner heal will retry from the database.", id);
                }
            }
            if (publishFailed) await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, ct).ConfigureAwait(false);
            if (worked) continue;
            var waitUntil = nextHolderRefresh;
            if (HolderMayBeElsewhere && nextExposureRefresh < waitUntil) waitUntil = nextExposureRefresh;
            var waitFrom = timeProvider.GetTimestamp();
            var delay = waitUntil > waitFrom ? timeProvider.GetElapsedTime(waitFrom, waitUntil) : TimeSpan.Zero;
            delay = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(delay.TotalMilliseconds)));
            if (signalWait is null)
            {
                Interlocked.Increment(ref signalWaitCreations);
                signalWait = signal.WaitAsync(ct);
            }
            using var delayCancellation = new CancellationTokenSource();
            Interlocked.Increment(ref delayWaitCreations);
            var delayTask = Task.Delay(delay, timeProvider, delayCancellation.Token);
            Volatile.Write(ref parked, new ParkedPass(requestsSeen, signalWait, delayTask));
            try
            {
                await Task.WhenAny(signalWait, delayTask).ConfigureAwait(false);
                if (signalWait.IsCompleted)
                {
                    await signalWait.ConfigureAwait(false);
                    signalWait = null;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            finally { await delayCancellation.CancelAsync().ConfigureAwait(false); }
        }
    }

    private long DeadlineAfter(TimeSpan interval) =>
        timeProvider.GetTimestamp() + (long)(interval.Ticks * ((double)timeProvider.TimestampFrequency / TimeSpan.TicksPerSecond));

    private async Task<bool> RefreshExposureAsync(CancellationToken ct)
    {
        using var scope = scopes.BeginBackground();
        if (generations.TryPin() is not { } pinned) return false;
        var state = pinned.Get<MatterBridgeState>(MatterBridgeReconciler.Type);
        var deviceState = pinned.Get<DeviceState>(DeviceReconciler.Type);

        var userId = await systemUserResolver.GetSystemUserIdAsync(ct).ConfigureAwait(false);
        var services = await hostServicesFactory.CreateAsync(new PluginHostServicesContext(
            PluginHostServicesFlow.ConfigFlow,
            MatterBridgeWellKnownIds.MatterBridge,
            IdIsPluginInstance: false,
            PluginGrant.BundledRepositoryId,
            MatterBridgeWellKnownIds.AdapterType,
            ReadPermissions,
            userId,
            logger), ct).ConfigureAwait(false);
        try
        {
            var access = services.TryGet<IDeviceReadAccess>();
            if (access is null) return true;
            var devices = await access.GetVisibleDevicesForUserAsync(userId, ct).ConfigureAwait(false);
            var current = new HashSet<Guid>();
            var currentControllers = new HashSet<Guid>();
            foreach (var device in devices)
            {
                if (!deviceState.TryGetRecord(device.Id, out var record)
                    || !Enum.TryParse<DeviceType>(record.DeviceType, ignoreCase: false, out var type)
                    || !MatterBridgeProjection.IsEligibleType(type, exposeCoordinators: true)) continue;
                if (!state.ExposedDevices.ContainsKey(device.Id)) continue;
                current.Add(device.Id);
                if (type == DeviceType.SceneController) currentControllers.Add(device.Id);
            }
            exposedSceneControllers = currentControllers;
            exposed = current;
            return true;
        }
        finally
        {
            if (services is IAsyncDisposable disposable) await disposable.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Signal()
    {
        try
        {
            if (Volatile.Read(ref stopped) != 0 || signal.CurrentCount != 0) return;
            signal.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private void SignalPress()
    {
        try
        {
            if (Volatile.Read(ref stopped) != 0 || pressSignal.CurrentCount != 0) return;
            pressSignal.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref stopped, 1) == 0)
        {
            typedFeed.UnsubscribeCanonical(OnState);
            eventFeed.Unsubscribe(eventHandler);
            stateSubscription?.Dispose();
            stateSubscription = null;
            await stop.CancelAsync().ConfigureAwait(false);
        }
        if (loop is not null) try { await loop.WaitAsync(cancellationToken).ConfigureAwait(false); } catch (OperationCanceledException) { }
        if (pressLoop is not null) try { await pressLoop.WaitAsync(cancellationToken).ConfigureAwait(false); } catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        stop.Dispose();
        signal.Dispose();
        pressSignal.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "A Matter bridge button press for device {DeviceId} could not be forwarded.")]
    private static partial void LogButtonPressForwardFailed(ILogger logger, Exception exception, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A Matter bridge button press for device {DeviceId} waited past the forward budget and was dropped.")]
    private static partial void LogButtonPressDropped(ILogger logger, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "No replica held a subscription for a Matter bridge button press for device {DeviceId}.")]
    private static partial void LogButtonPressNoSubscriber(ILogger logger, Guid deviceId);
}
