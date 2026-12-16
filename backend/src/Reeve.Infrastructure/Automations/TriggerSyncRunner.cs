using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Collections.Frozen;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

using Reeve.Cluster;

namespace Reeve.Infrastructure.Automations;

public sealed partial class TriggerSyncRunner(
    IServiceScopeFactory scopeFactory,
    TriggerPluginRegistry triggerRegistry,
    IWorkflowEngine workflowEngine,
    AutomationTriggerReloader reloader,
    ISafeModeState safeModeState,
    ILogger<TriggerSyncRunner> logger,
    TriggerRunDispatcher runDispatcher,
    ReeveWorkflowWakeSource wakeSource,
    AutomationTriggerMatchGate matchGate,
    IWorkflowFireDedup fireDedup,
    IOptions<WorkflowOptions> workflowOptions,
    [FromKeyedServices("trigger-start")] TimeProvider timeProvider,
    ReplicaEligibility eligibility,
    Reeve.Infrastructure.Plugins.Cluster.IPluginGenerationGuard generationGuard,
    ITriggerSyncSource syncSource,
    IReplicaPhase phase,
    TriggerLanes lanes,
    Placement.FireStartForwarding fireStarts) : IArmedTriggerGrants, Placement.IForwardedFireRuns
{
    private static readonly TimeSpan TriggerStartTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NotServingRetryPause = TimeSpan.FromMilliseconds(250);
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ReplicaEligibility _eligibility = eligibility;
    private readonly ConcurrentDictionary<Guid, TriggerArmFailure> _armFailures = new();
    internal static readonly TimeSpan ArmAlertMinimumAge = TimeSpan.FromSeconds(30);
    internal const int ArmAlertSettledPassesBetweenReads = 10;
    private readonly ConcurrentDictionary<Guid, ArmFailureOwner> _armFailureOwners = new();
    private readonly ConcurrentDictionary<Guid, byte> _triggersWaitingForPool = new();
    private readonly ArmAlertPass _leaderAlertPass = new();
    private readonly ArmAlertPass _hostAlertPass = new();
    private readonly ConcurrentDictionary<Guid, TriggerStartAttempt> _pendingStarts = new();
    internal event Action<Guid>? PendingStartCleared;
    public IReadOnlyDictionary<Guid, TriggerArmFailure> ArmFailures =>
        new ReadOnlyDictionary<Guid, TriggerArmFailure>(_armFailures.ToDictionary(entry => entry.Key, entry => entry.Value));
    private readonly Dictionary<Guid, ArmedTrigger> _activeTriggers = [];
    private readonly Dictionary<Guid, TriggerLane> _armedLanes = [];

    private readonly SemaphoreSlim _syncLock = new(1, 1);

    private readonly ConcurrentDictionary<Guid, PluginGrantSnapshot> _armedGrants = new();

    private readonly ConcurrentDictionary<Guid, PluginGrantSnapshot> _staleArms = new();

    private readonly Dictionary<TriggerLoop, HashSet<Guid>> _danglingWarned = new()
    {
        [TriggerLoop.Leader] = [],
        [TriggerLoop.EveryReplica] = [],
    };

    private readonly ConcurrentDictionary<(Guid AutomationId, Guid DeviceId), byte> _hiddenFiringDevices = new();

    private readonly WorkflowStartRefusalLog _refusals = new();

    private readonly int _maxPayloadValueBytes = workflowOptions.Value.MaxPayloadValueBytes;
    private readonly TimeSpan _fireDedupWindow = TimeSpan.FromSeconds(workflowOptions.Value.Engine.FireDedupWindowSeconds);

    internal static IReadOnlyDictionary<string, object?> BuildTriggerWakeData(
        Guid triggerId,
        IReadOnlyDictionary<string, object?>? payload,
        DateTimeOffset firedAtUtc,
        int maxValueBytes) =>
        new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["triggerData"] = BuildTriggerDataEnvelope(triggerId, payload, firedAtUtc, maxValueBytes)
        };

    internal static JsonObject BuildTriggerDataEnvelope(
        Guid triggerId,
        IReadOnlyDictionary<string, object?>? payload,
        DateTimeOffset firedAtUtc,
        int maxValueBytes)
    {
        var envelope = payload is null || payload.Count == 0
            ? new JsonObject()
            : WorkflowPayloadSanitizer.Sanitize(payload, maxValueBytes);

        envelope[TriggerEnvelope.TriggerIdKey] = triggerId.ToString();
        envelope[TriggerEnvelope.IdKey] = triggerId.ToString();
        envelope[TriggerEnvelope.FiredAtKey] = firedAtUtc.ToString("O");

        return envelope;
    }

    private static readonly HashSet<string> FeedDrivenTriggerTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "StateChange", "DeviceEvent", "GeofenceEnter", "GeofenceLeave",

            "CameraObjectDetected", "CameraPlateRecognized", "CameraSoundDetected", "CameraMotion",
        };

    public static bool IsFeedDrivenTriggerType(string triggerTypeId) => FeedDrivenTriggerTypes.Contains(triggerTypeId);

    public const string ReservedTriggerIdKey = "__triggerId";

    public static readonly IReadOnlySet<string> HostReservedTriggerConfigKeys =
        new[] { ReservedTriggerIdKey }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public async Task<bool> RunCycleAsync(CancellationToken cancellationToken, TriggerLoop loop = TriggerLoop.Leader)
    {
        if (safeModeState.IsActive) return true;

        return await SyncTriggersAsync(loop, cancellationToken);
    }

    public async Task RunSyncLoopAsync(TriggerLoop loop, TimeSpan backstop, CancellationToken cancellationToken)
    {
        using var requests = reloader.SubscribeSyncRequests();
        while (true)
        {
            var served = true;
            var synced = false;
            try
            {
                var safeMode = safeModeState.IsActive;
                served = await RunCycleAsync(cancellationToken, loop);
                synced = served && !safeMode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Trigger sync cycle failed (loop: {Loop}).", loop);
            }

            if (synced && !await TryReconcileArmAlertsAsync(loop, cancellationToken))
                return;

            if (!await TryWaitForNextCycleAsync(requests, served, backstop, cancellationToken))
                return;
        }
    }

    private async Task<bool> TryReconcileArmAlertsAsync(TriggerLoop loop, CancellationToken cancellationToken)
    {
        try
        {
            await (loop == TriggerLoop.Leader
                ? ReconcileArmAlertsAsync(cancellationToken)
                : ReconcileHostArmAlertsAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Reconciling the alerts of triggers that cannot be armed failed; the next sync retries.");
        }

        return true;
    }

    private async Task<bool> TryWaitForNextCycleAsync(
        AutomationTriggerReloader.TriggerSyncRequests requests, bool served, TimeSpan backstop, CancellationToken cancellationToken)
    {
        try
        {
            if (served)
                await requests.WaitAsync(backstop, cancellationToken);
            else
            {
                await syncSource.WaitUntilServingAsync(backstop, cancellationToken);

                await Task.Delay(NotServingRetryPause, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return true;
    }

    public Task StopFeedDrivenTriggersAsync() => StopLoopAsync(TriggerLoop.EveryReplica);

    public Task StopLeaderOwnedTriggersAsync() => StopLoopAsync(TriggerLoop.Leader);

    private async Task StopLoopAsync(TriggerLoop loop)
    {
        await _syncLock.WaitAsync(CancellationToken.None);
        try
        {
            foreach (var triggerId in _armFailureOwners
                         .Where(entry => TriggerLanes.Stops(loop, entry.Value.Lane))
                         .Select(entry => entry.Key).ToArray())
                ClearArmFailure(triggerId);
            (loop == TriggerLoop.Leader ? _leaderAlertPass : _hostAlertPass).Reset();

            var ids = _armedLanes
                .Where(entry => TriggerLanes.Stops(loop, entry.Value))
                .Select(entry => entry.Key)
                .ToList();
            foreach (var triggerId in ids)
            {
                await StopTriggerAsync(triggerId);
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task<bool> SyncTriggersAsync(TriggerLoop loop, CancellationToken cancellationToken)
    {
        await _syncLock.WaitAsync(cancellationToken);
        try
        {
            var input = await syncSource.TryReadAsync(cancellationToken);
            if (input is null) return false;

            var plan = PlanSync(input, loop);
            await ApplySyncAsync(plan, loop, cancellationToken);
            return true;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private SyncPlan PlanSync(TriggerSyncInput input, TriggerLoop loop)
    {
        var forceRestartTypes = reloader.DrainTypeRestarts(typeId => TriggerLanes.Drains(loop, lanes.LaneOf(typeId)));
        var allActive = input.EnabledTriggers;

        IReadOnlyList<TriggerSyncRow> activeTriggers = allActive.Where(t => lanes.Arms(loop, t)).ToList();
        var danglingTriggerIds = WarnOnDanglingDeviceReferences(loop, input.DeviceExists, activeTriggers);
        if (danglingTriggerIds.Count > 0)
        {
            activeTriggers = activeTriggers.Where(t => !danglingTriggerIds.Contains(t.Id)).ToList();
        }

        return new SyncPlan(forceRestartTypes, activeTriggers, HostLaneRowsHeldHere(loop, allActive));
    }

    private List<TriggerSyncRow> HostLaneRowsHeldHere(TriggerLoop loop, IReadOnlyList<TriggerSyncRow> rows) =>
        loop == TriggerLoop.Leader
            ? rows.Where(row => lanes.Arms(TriggerLoop.EveryReplica, row) && lanes.LaneOf(row) == TriggerLane.Host).ToList()
            : [];

    private async Task ApplySyncAsync(SyncPlan plan, TriggerLoop loop, CancellationToken cancellationToken)
    {
        var activeTriggerIds = plan.ActiveTriggers.Select(t => t.Id).ToHashSet();
        ClearUndesiredArmFailures(loop, activeTriggerIds);

        if (plan.ForceRestartTypes.Count > 0)
        {
            await StopForcedRestartsAsync(plan.ForceRestartTypes, plan.ActiveTriggers);
        }

        await StopStaleArmsAsync(loop);

        AdoptHostLaneArms(plan.HostLaneRows);

        var toRemove = _armedLanes
            .Where(entry => TriggerLanes.Arms(loop, entry.Value) && !activeTriggerIds.Contains(entry.Key))
            .Select(entry => entry.Key)
            .ToList();
        foreach (var triggerId in toRemove)
        {
            await StopTriggerAsync(triggerId);
        }

        await ReconcileActiveTriggersAsync(plan.ActiveTriggers, cancellationToken);
    }

    private void AdoptHostLaneArms(IReadOnlyList<TriggerSyncRow> hostLaneRows)
    {
        foreach (var row in hostLaneRows)
        {
            if (_activeTriggers.ContainsKey(row.Id))
            {
                _armedLanes[row.Id] = TriggerLane.Host;
            }
        }
    }

    private sealed record SyncPlan(
        IReadOnlyCollection<string> ForceRestartTypes,
        IReadOnlyList<TriggerSyncRow> ActiveTriggers,
        IReadOnlyList<TriggerSyncRow> HostLaneRows);

    private void ClearUndesiredArmFailures(TriggerLoop loop, HashSet<Guid> desiredTriggerIds)
    {
        foreach (var (triggerId, owner) in _armFailureOwners.ToArray())
        {
            if (TriggerLanes.Arms(loop, owner.Lane) && !desiredTriggerIds.Contains(triggerId))
                ClearArmFailure(triggerId);
        }
    }

    private async Task StopForcedRestartsAsync(
        IReadOnlyCollection<string> forceRestartTypes, IReadOnlyList<TriggerSyncRow> activeTriggers)
    {
        var typeSet = new HashSet<string>(forceRestartTypes, StringComparer.OrdinalIgnoreCase);
        var toRestart = activeTriggers
            .Where(t => typeSet.Contains(t.TriggerTypeId) && _activeTriggers.ContainsKey(t.Id))
            .Select(t => t.Id)
            .ToList();
        foreach (var triggerId in toRestart)
        {
            await StopTriggerAsync(triggerId);
        }
    }

    private async Task StopStaleArmsAsync(TriggerLoop loop)
    {
        foreach (var triggerId in _staleArms.Keys)
        {
            var armedLane = _armedLanes.GetValueOrDefault(triggerId, TriggerLane.Leader);
            if (TriggerLanes.Arms(loop, armedLane)
                && _staleArms.TryRemove(triggerId, out var seen)
                && _armedGrants.TryGetValue(triggerId, out var held)
                && ReferenceEquals(held, seen))
            {
                await StopTriggerAsync(triggerId);
            }
        }
    }

    private async Task ReconcileActiveTriggersAsync(
        IReadOnlyList<TriggerSyncRow> activeTriggers, CancellationToken cancellationToken)
    {
        foreach (var trigger in activeTriggers)
        {
            var lane = lanes.LaneOf(trigger);
            if (_activeTriggers.TryGetValue(trigger.Id, out var existing))
            {
                if (existing.Identity == new ArmedTriggerIdentity(trigger.TriggerTypeId, trigger.ConfigurationJson)
                    && triggerRegistry.Find(trigger.TriggerTypeId) is not null
                    && existing.Plugin is not ILosableTrigger { IsLost: true })
                {
                    existing.LastKnownRun = trigger.RunParameters;
                    _armedLanes[trigger.Id] = lane;
                    continue;
                }
                await StopTriggerAsync(trigger.Id);
            }
            await StartTriggerAsync(trigger, cancellationToken);
            if (_activeTriggers.ContainsKey(trigger.Id))
                _armedLanes[trigger.Id] = lane;
        }
    }

    private HashSet<Guid> WarnOnDanglingDeviceReferences(
        TriggerLoop loop,
        Func<Guid, bool> deviceExists,
        IReadOnlyCollection<TriggerSyncRow> activeTriggers)
    {
        var referencing = activeTriggers
            .Select(trigger => (trigger, deviceId: TriggerDeviceReference.Read(trigger.ConfigurationJson)))
            .Where(entry => entry.deviceId.HasValue)
            .ToList();

        var danglingWarned = _danglingWarned[loop];
        if (referencing.Count == 0)
        {
            danglingWarned.Clear();
            return [];
        }

        var stillDangling = new HashSet<Guid>();
        foreach (var (trigger, deviceId) in referencing)
        {
            if (deviceExists(deviceId!.Value))
                continue;

            if (IsDeviceBoundTriggerType(trigger.TriggerTypeId))
                stillDangling.Add(trigger.Id);
            if (danglingWarned.Add(trigger.Id))
            {
                logger.LogWarning(
                    "Trigger {TriggerId} ({TriggerTypeId}) of automation {AutomationId} references device "
                    + "{DeviceId}, which no longer exists. The automation is enabled but this trigger can never "
                    + "fire — re-point it at the current device.",
                    trigger.Id, trigger.TriggerTypeId, trigger.AutomationId, deviceId.Value);
            }
        }

        danglingWarned.IntersectWith(stillDangling);
        return stillDangling;
    }

    internal static bool IsDeviceBoundTriggerType(string triggerTypeId) =>
        triggerTypeId.Equals("StateChange", StringComparison.OrdinalIgnoreCase)
        || triggerTypeId.Equals("DeviceEvent", StringComparison.OrdinalIgnoreCase)
        || triggerTypeId.Equals("CameraObjectDetected", StringComparison.OrdinalIgnoreCase)
        || triggerTypeId.Equals("CameraPlateRecognized", StringComparison.OrdinalIgnoreCase)
        || triggerTypeId.Equals("CameraSoundDetected", StringComparison.OrdinalIgnoreCase)
        || triggerTypeId.Equals("CameraMotion", StringComparison.OrdinalIgnoreCase);

    private async Task StartTriggerAsync(
        TriggerSyncRow trigger,
        CancellationToken cancellationToken)
    {
        var factory = triggerRegistry.Find(trigger.TriggerTypeId);
        if (factory == null)
        {
            RecordUnregisteredTriggerType(trigger);
            return;
        }

        var attempt = new TriggerStartAttempt();
        if (!_pendingStarts.TryAdd(trigger.Id, attempt))
        {
            LogStartStillPending(logger, trigger.Id);
            return;
        }

        ITriggerPlugin? plugin = null;
        var started = false;
        var delegated = false;
        Task? startTask = null;
        var startCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? ownedStartCancellation = startCancellation;
        OperationCanceledException? cancellationException = null;
        try
        {
            var builtOn = generationGuard.BeginBuild();

            string configurationJson;
            using (var protectorScope = scopeFactory.CreateScope())
            {
                var protector = protectorScope.ServiceProvider.GetService<TriggerConfigProtector>();
                configurationJson = protector?.Unprotect(trigger.TriggerTypeId, trigger.ConfigurationJson, trigger.Id)
                    ?? trigger.ConfigurationJson;
            }
            var config = ParseTriggerConfiguration(configurationJson);

            config[ReservedTriggerIdKey] = trigger.Id.ToString();
            plugin = factory.Create(config);
            (plugin as IGrantScopedPlugin)?.BuildOn(builtOn);
            var armed = new ArmedTrigger(
                plugin, new ArmedTriggerIdentity(trigger.TriggerTypeId, trigger.ConfigurationJson), trigger.RunParameters,
                startCancellation);
            var context = CreateTriggerContext(trigger, armed, attempt);

            startTask = Task.Run(() => plugin.StartAsync(context, startCancellation.Token), CancellationToken.None);
            try
            {
                await startTask.WaitAsync(TriggerStartTimeout, _timeProvider, cancellationToken);
            }
            catch (TimeoutException)
            {
                RecordStartTimeout(trigger, attempt, startCancellation);
                ownedStartCancellation = null;
                _ = Task.Run(() => ObserveAbandonedStartAsync(trigger.Id, plugin, startTask, attempt, startCancellation), CancellationToken.None);
                return;
            }
            var grant = (plugin as IGrantScopedPlugin)?.GrantSnapshot;
            bool Publish()
            {
                ownedStartCancellation = null;
                return PublishArmed(trigger.Id, armed, grant);
            }

            var publishedArm = grant is null ? Publish() : generationGuard.TryArm(grant.PluginTypeId, builtOn, Publish);
            if (publishedArm)
            {
                ClearArmFailure(trigger.Id);

                LogTriggerStarted(logger, trigger.Id, trigger.TriggerTypeId, trigger.AutomationId);
                started = true;
            }
            else
            {
                LogTriggerRearmedAfterGrantChange(logger, trigger.Id, trigger.TriggerTypeId);
                var dropped = plugin;
                plugin = null;
                await StopAndDisposeTriggerAsync(trigger.Id, dropped).ConfigureAwait(false);
                startCancellation.Dispose();
                ownedStartCancellation = null;
                reloader.RequestSyncHere();
            }
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            attempt.Abandon();
            if (IsStartWorthObserving(plugin, startTask))
            {
                ownedStartCancellation = null;
                _ = Task.Run(() => ObserveAbandonedStartAsync(trigger.Id, plugin, startTask, attempt, startCancellation), CancellationToken.None);
                delegated = true;
                started = true;
            }
            cancellationException = ex;
        }
        catch (Exception ex)
        {
            SetArmFailure(trigger, new TriggerArmFailure(
                TriggerArmFailureReason.Faulted, ex.Message, _timeProvider.GetUtcNow()));
            LogStartFailure(trigger, ex);
        }

        if (plugin is not null && !started)
            await DisposeTriggerQuietlyAsync(trigger.Id, plugin).ConfigureAwait(false);
        ownedStartCancellation?.Dispose();

        if (!delegated)
            ClearPendingStart(trigger.Id, attempt);

        if (cancellationException is not null)
            ExceptionDispatchInfo.Capture(cancellationException).Throw();
    }

    private void RecordUnregisteredTriggerType(TriggerSyncRow trigger)
    {
        if (_armFailures.TryGetValue(trigger.Id, out var known) && known.Reason == TriggerArmFailureReason.TypeNotRegistered)
            return;
        logger.LogWarning("Trigger type '{TriggerTypeId}' not found for trigger {TriggerId}.", trigger.TriggerTypeId, trigger.Id);
        SetArmFailure(trigger, new TriggerArmFailure(
            TriggerArmFailureReason.TypeNotRegistered, null, _timeProvider.GetUtcNow()));
    }

    private bool PublishArmed(Guid triggerId, ArmedTrigger armed, PluginGrantSnapshot? grant)
    {
        _activeTriggers[triggerId] = armed;
        if (grant is not null)
            _armedGrants[triggerId] = grant;
        return true;
    }

    private static bool IsStartWorthObserving(
        [NotNullWhen(true)] ITriggerPlugin? plugin, [NotNullWhen(true)] Task? startTask) =>
        plugin is not null && startTask is not null
        && (!startTask.IsCompleted || startTask.IsCompletedSuccessfully);

    private TriggerContext CreateTriggerContext(TriggerSyncRow trigger, ArmedTrigger armed, TriggerStartAttempt attempt)
    {
        var automationId = trigger.AutomationId;
        var triggerId = trigger.Id;
        var firingDevice = IsDeviceBoundTriggerType(trigger.TriggerTypeId)
            ? TriggerDeviceReference.Read(trigger.ConfigurationJson)
            : null;

        return new TriggerContext(trigger.CreatedByUserId, async (fireKey, firePayload, ct) =>
        {
            if (attempt.IsAbandoned)
                return;

            if (!_eligibility.IsEligible) return;
            if (ct.IsCancellationRequested) return;

            var scopedFireKey = FireDedupKey.ScopedToTrigger(triggerId, fireKey);
            var run = armed.LastKnownRun;
            EnqueueFire(new QueuedFire(automationId, triggerId, armed.Identity, run,
                scopedFireKey, firePayload)
            {
                FiringDevice = firingDevice,
                OwnerMayView = firingDevice is { } device ? matchGate.OwnerMayViewFiringDeviceAsync(run.WorkflowId, device) : null,
            });
        });
    }

    private void RecordStartTimeout(
        TriggerSyncRow trigger, TriggerStartAttempt attempt, CancellationTokenSource startCancellation)
    {
        attempt.Abandon();
        _ = startCancellation.CancelAsync();
        SetArmFailure(trigger, new TriggerArmFailure(
            TriggerArmFailureReason.TimedOut, null, _timeProvider.GetUtcNow()));
        _triggersWaitingForPool.TryRemove(trigger.Id, out _);
        logger.LogWarning(
            "Starting trigger {TriggerId} ({TriggerTypeId}) exceeded {Timeout} and was abandoned.",
            trigger.Id, trigger.TriggerTypeId, TriggerStartTimeout);
    }

    private async Task<bool> StopAndDisposeTriggerAsync(Guid triggerId, ITriggerPlugin plugin)
    {
        try
        {
            await RunTriggerCallAsync(triggerId, nameof(ITriggerPlugin.StopAsync), plugin.StopAsync).ConfigureAwait(false);
        }
        catch (PluginLifecycleOverrunException overrun)
        {
            logger.LogWarning(overrun, "Stopping trigger {TriggerId} failed.", triggerId);
            _ = PluginLifecycleCall.DisposeOnceEnded(overrun.Abandoned, plugin, null, _timeProvider, logger, $"trigger {triggerId}");
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Stopping trigger {TriggerId} failed.", triggerId);
            await DisposeTriggerQuietlyAsync(triggerId, plugin).ConfigureAwait(false);
            return false;
        }
        return await DisposeTriggerQuietlyAsync(triggerId, plugin).ConfigureAwait(false);
    }

    private async Task<bool> DisposeTriggerQuietlyAsync(Guid triggerId, ITriggerPlugin plugin)
    {
        try
        {
            await RunTriggerCallAsync(triggerId, nameof(ITriggerPlugin.DisposeAsync), _ => plugin.DisposeAsync().AsTask())
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Disposing trigger {TriggerId} failed.", triggerId);
            return false;
        }
    }

    private Task RunTriggerCallAsync(Guid triggerId, string member, Func<CancellationToken, Task> call) =>
        PluginLifecycleCall.RunAsync(call, member, PluginLifecycleCall.Budget, _timeProvider, logger, $"trigger {triggerId}",
            cancellationToken: CancellationToken.None);

    private async Task ObserveAbandonedStartAsync(
        Guid triggerId,
        ITriggerPlugin plugin,
        Task startTask,
        TriggerStartAttempt attempt,
        CancellationTokenSource startCancellation)
    {
        var startedSuccessfully = false;
        try
        {
            await startTask.ConfigureAwait(false);
            startedSuccessfully = true;
        }
        catch (Exception ex)
        {
            LogAbandonedStartFailed(logger, ex, triggerId);
        }

        try
        {
            if (startedSuccessfully)
                await StopAndDisposeTriggerAsync(triggerId, plugin).ConfigureAwait(false);
            else
                await DisposeTriggerQuietlyAsync(triggerId, plugin).ConfigureAwait(false);
        }
        finally
        {
            startCancellation.Dispose();
            ClearPendingStart(triggerId, attempt);
        }
    }

    private void ClearPendingStart(Guid triggerId, TriggerStartAttempt attempt)
    {
        if (!_pendingStarts.TryGetValue(triggerId, out var current) || !ReferenceEquals(current, attempt))
            return;
        if (!_pendingStarts.TryRemove(triggerId, out _))
            return;

        try
        {
            PendingStartCleared?.Invoke(triggerId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "A pending-start observer failed for trigger {TriggerId}.", triggerId);
        }

    }

    private sealed class TriggerStartAttempt
    {
        private int _abandoned;
        public bool IsAbandoned => Volatile.Read(ref _abandoned) != 0;
        public void Abandon() => Interlocked.Exchange(ref _abandoned, 1);
    }

    private sealed class ArmedTrigger(
        ITriggerPlugin plugin, ArmedTriggerIdentity identity, AutomationRunParameters lastKnownRun,
        CancellationTokenSource startCancellation)
    {
        private AutomationRunParameters _lastKnownRun = lastKnownRun;

        public ITriggerPlugin Plugin { get; } = plugin;

        public CancellationTokenSource StartCancellation { get; } = startCancellation;

        public ArmedTriggerIdentity Identity { get; } = identity;

        public AutomationRunParameters LastKnownRun
        {
            get => Volatile.Read(ref _lastKnownRun);
            set => Volatile.Write(ref _lastKnownRun, value);
        }
    }

    private sealed record QueuedFire(
        Guid AutomationId,
        Guid TriggerId,
        ArmedTriggerIdentity Identity,
        AutomationRunParameters LastKnownRun,
        string? FireKey,
        IReadOnlyDictionary<string, object?>? RawPayload)
    {
        public Guid? FiringDevice { get; init; }
        public Task<OwnerDeviceAnswer>? OwnerMayView { get; init; }
        public bool ShouldRun { get; set; } = true;
        public IReadOnlyDictionary<string, object?>? Payload { get; set; }
        public string? Dropped { get; set; }
    }

    public bool TryEnqueueFireNotArmedHere(
        Guid automationId,
        Guid triggerId,
        ArmedTriggerIdentity identity,
        AutomationRunParameters lastKnownRun)
    {
        if (!_eligibility.IsEligible) return false;

        return EnqueueFire(new QueuedFire(automationId, triggerId, identity, lastKnownRun, FireKey: null, RawPayload: null));
    }

    private bool EnqueueFire(QueuedFire fire) =>
        runDispatcher.TryEnqueueFire(
            fire.AutomationId,
            fire.TriggerId,
            token => TryClaimFireAsync(fire, token),
            token => NotifyWaitersAsync(fire, token),
            (admissionDecided, token) => RunFireAsync(fire, admissionDecided, token));

    private async Task NotifyWaitersAsync(QueuedFire fire, CancellationToken ct)
    {
        var payload = TriggerPayloadBounds.Apply(fire.RawPayload, out var droppedKeys, out var droppedCount);
        fire.Payload = payload;
        if (droppedCount > 0)
        {
            logger.LogWarning("Trigger {TriggerId} ({TriggerTypeId}) of automation {AutomationId} fired with {DroppedCount} payload key(s) outside the bound ({DroppedKeys}).",
                fire.TriggerId, fire.Identity.TriggerTypeId, fire.AutomationId, droppedCount,
                TriggerPayloadBounds.Describe(droppedKeys, droppedCount));
            fire.Dropped = TriggerPayloadBounds.Describe(droppedKeys, droppedCount);
        }
        try
        {
            var woken = await wakeSource.WakeAndNameRunsWaitingForAsync(
                fire.TriggerId.ToString(),
                () => BuildTriggerWakeData(fire.TriggerId, fire.Payload, DateTimeOffset.UtcNow, _maxPayloadValueBytes),
                token => matchGate.AllowsWakeAsync(fire.TriggerId, fire.Identity, token),
                ct);

            if (fire.Dropped is not null)
            {
                foreach (var run in woken.Distinct())
                    await NoteDroppedKeysAsync(run, fire.TriggerId, fire.Dropped, "The trigger's payload handed to this run's wait came without", ct);
            }
        }
        catch (Exception resumeEx) when (!ct.IsCancellationRequested)
        {
            ReeveWorkflowWakeSource.SayTheWakeFailed(logger, resumeEx, fire.TriggerId);
        }
    }

    private async Task<bool> TryClaimFireAsync(QueuedFire fire, CancellationToken ct)
    {
        if (!_eligibility.IsEligible) return false;
        if (fire.OwnerMayView is { } ownerMayView && !await OwnerSeesFiringDeviceAsync(fire, ownerMayView).ConfigureAwait(false))
        {
            fire.ShouldRun = false;
            return false;
        }
        if (fire.FireKey is null) return true;
        if (phase.Current != ReplicaPhase.Serving) return false;
        try
        {
            var claimed = await fireDedup.TryClaimFireAsync(
                WithArmedIdentity(fire.FireKey, fire.Identity), _fireDedupWindow, ct)
                .WaitAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
            fire.ShouldRun = claimed;
            return claimed;
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning(ex, "Claiming trigger {TriggerId} fire timed out; allowing the fire through.", fire.TriggerId);
            return true;
        }
    }

    private async Task<bool> OwnerSeesFiringDeviceAsync(QueuedFire fire, Task<OwnerDeviceAnswer> ownerMayView)
    {
        var hidden = (fire.AutomationId, fire.FiringDevice!.Value);
        var answer = await ownerMayView.ConfigureAwait(false);
        if (answer == OwnerDeviceAnswer.MayView)
        {
            _hiddenFiringDevices.TryRemove(hidden, out _);
            return true;
        }

        if (answer == OwnerDeviceAnswer.MayNotView && _hiddenFiringDevices.TryAdd(hidden, 0))
        {
            LogHiddenDeviceBlocksFire(logger, fire.AutomationId, hidden.Value, fire.TriggerId);
        }
        return false;
    }

    private static string WithArmedIdentity(string key, ArmedTriggerIdentity identity)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{identity.TriggerTypeId}\n{identity.ConfigurationJson}"));
        return key + "|arm:" + Convert.ToHexString(bytes);
    }

    private async Task RunFireAsync(QueuedFire fire, Action admissionDecided, CancellationToken ct)
    {
        if (!fire.ShouldRun) return;
        var run = await matchGate.AdmitRunAsync(fire.AutomationId, fire.TriggerId, fire.Identity, fire.LastKnownRun, ct);
        if (run is null) return;

        var start = new Placement.FireRunStart(
            fire.AutomationId, fire.TriggerId, run.WorkflowId, fire.Payload, run.InputParametersJson, run.IsDebugMode, fire.Dropped);
        if (await fireStarts.StartAtPoolHostAsync(start, ct) is not Placement.ForwardedStart.RunHere)
        {
            admissionDecided();
            return;
        }

        await StartHereAsync(start, _ => admissionDecided(), ct);
    }

    bool Placement.IForwardedFireRuns.TryEnqueue(Placement.FireRunStart start, Action<WorkflowAdmissionDecision?> decided) =>
        runDispatcher.TryEnqueueOnFreeWorker(start.AutomationId, start.TriggerId, async ct =>
        {
            try
            {
                await StartHereAsync(start, decision => decided(decision), ct);
            }
            finally
            {
                decided(null);
            }
        });

    private async Task StartHereAsync(Placement.FireRunStart start, Action<WorkflowAdmissionDecision> admissionDecided, CancellationToken ct)
    {
        try
        {
            var inputParameters = string.IsNullOrWhiteSpace(start.InputParametersJson)
                ? null
                : System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(start.InputParametersJson);

            var ran = new WorkflowSubRunOutcome();
            await _refusals.StartAsync(workflowEngine, logger, new WorkflowStart(start.WorkflowId)
            {
                Fire = new WorkflowFire
                {
                    AutomationId = start.AutomationId,
                    TriggerId = start.TriggerId,
                    Payload = start.Payload ?? WorkflowFire.EmptyPayload,
                },
                Inputs = inputParameters,
                Outcome = ran,
                Observation = new WorkflowRunObservation
                {
                    RecordLogEntries = start.RecordLogEntries,
                    OnAdmissionDecided = admissionDecided,
                },
            }, ct);
            if (start.DroppedKeys is { } dropped && ran.Reported)
                await NoteDroppedKeysAsync(ran.ExecutionLogId, start.TriggerId, dropped, "The trigger's payload reached this run without", ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (RemovedTargetRunFailure.Of(ex) is { } removed)
        {
            logger.LogWarning("Workflow {WorkflowId} for trigger {TriggerId} failed at node {NodeId}: {Reason} Re-point or remove the reference in the automation, or in the scene it activates.",
                start.WorkflowId, start.TriggerId, removed.NodeId, removed.Message);
        }
        catch (Exception ex) when (OfflineTargetRunFailure.Of(ex) is { } offline)
        {
            logger.LogWarning("Workflow {WorkflowId} for trigger {TriggerId} failed at node {NodeId}: {Reason}",
                start.WorkflowId, start.TriggerId, offline.NodeId, offline.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error executing workflow {WorkflowId} for trigger {TriggerId}.", start.WorkflowId, start.TriggerId);
        }
    }

    private async Task NoteDroppedKeysAsync(Guid executionLogId, Guid triggerId, string dropped, string lead, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var journal = scope.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext>();
            journal.WorkflowExecutionLogEntries.Add(new ReeveWorkflow.Core.Model.WorkflowExecutionLogEntry(
                Guid.NewGuid(), executionLogId, nodeId: string.Empty, blockTypeId: string.Empty,
                ReeveWorkflow.Core.Model.LogEntryLevel.Warning,
                $"{lead} {dropped}. {TriggerPayloadBounds.Rule}",
                dataJson: null, iterationIndex: null, callStackJson: null, DateTimeOffset.UtcNow));
            await journal.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The payload keys trigger {TriggerId} left out could not be noted in run {ExecutionLogId}.",
                triggerId, executionLogId);
        }
    }

    public static Dictionary<string, string> ParseTriggerConfiguration(string? configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson))
            return new Dictionary<string, string>();

        var parsed = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(configurationJson);
        if (parsed == null)
            return new Dictionary<string, string>();

        var result = new Dictionary<string, string>(parsed.Count);
        foreach (var (key, value) in parsed)
        {
            if (HostReservedTriggerConfigKeys.Contains(key))
            {
                continue;
            }

            switch (value.ValueKind)
            {
                case System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined:
                    break;
                case System.Text.Json.JsonValueKind.String:
                    result[key] = value.GetString() ?? string.Empty;
                    break;
                case System.Text.Json.JsonValueKind.True:
                    result[key] = "true";
                    break;
                case System.Text.Json.JsonValueKind.False:
                    result[key] = "false";
                    break;
                default:
                    result[key] = value.GetRawText();
                    break;
            }
        }

        return result;
    }

    IReadOnlyList<ArmedTriggerGrant> IArmedTriggerGrants.ArmedGrants() =>
        _armedGrants.Select(entry => new ArmedTriggerGrant(entry.Key, entry.Value)).ToArray();

    void IArmedTriggerGrants.RequestRearm(ArmedTriggerGrant seen)
    {
        _staleArms[seen.TriggerId] = seen.Grant;
        reloader.RequestSyncHere();
    }

    private async Task StopTriggerAsync(Guid triggerId)
    {
        _armedGrants.TryRemove(triggerId, out _);
        _armedLanes.Remove(triggerId);
        if (_activeTriggers.Remove(triggerId, out var state))
        {
            if (await StopAndDisposeTriggerAsync(triggerId, state.Plugin).ConfigureAwait(false))
                LogTriggerStopped(logger, triggerId);
            state.StartCancellation.Dispose();
        }
    }

    private void SetArmFailure(TriggerSyncRow trigger, TriggerArmFailure failure)
    {
        var placement = lanes.PlacementOf(trigger.TriggerTypeId);
        _armFailureOwners.AddOrUpdate(
            trigger.Id,
            _ => new ArmFailureOwner(trigger.TriggerTypeId, trigger.AutomationId, failure.FailedAtUtc, placement.Lane, placement.PoolId),
            (_, known) => known with
            {
                TriggerTypeId = trigger.TriggerTypeId,
                AutomationId = trigger.AutomationId,
                Lane = placement.Lane,
                PoolId = placement.PoolId,
            });
        _armFailures[trigger.Id] = failure;
    }

    private void ClearArmFailure(Guid triggerId)
    {
        _armFailures.TryRemove(triggerId, out _);
        _armFailureOwners.TryRemove(triggerId, out _);
        _triggersWaitingForPool.TryRemove(triggerId, out _);
    }

    private void LogStartFailure(TriggerSyncRow trigger, Exception exception)
    {
        if (PooledCallFailures.IsNotPoolHost(exception))
        {
            _triggersWaitingForPool.TryRemove(trigger.Id, out _);
            LogTriggerRefusedByNonHost(logger, trigger.Id, trigger.TriggerTypeId, exception.Message);
            return;
        }

        if (exception is not PooledPluginCallException { UnsettledPoolId: { } poolId, Absence: { } absence })
        {
            _triggersWaitingForPool.TryRemove(trigger.Id, out _);
            logger.LogError(exception, "Failed to start trigger {TriggerId}.", trigger.Id);
            return;
        }

        if (_triggersWaitingForPool.TryAdd(trigger.Id, 0))
            LogTriggerWaitsForPool(logger, trigger.Id, trigger.TriggerTypeId, poolId, absence);
        else
            LogTriggerStillWaitsForPool(logger, trigger.Id, poolId, absence);
    }

    internal Task ReconcileArmAlertsAsync(CancellationToken cancellationToken) =>
        ReconcileArmAlertsAsync(
            _leaderAlertPass,
            lane => lane != TriggerLane.Host,
            (alerts, failing, token) => alerts.ReconcileAsync(failing, token),
            cancellationToken);

    internal void NotePoolPublished() => _hostAlertPass.RequestReread();

    internal Task ReconcileHostArmAlertsAsync(CancellationToken cancellationToken) =>
        lanes.IsClustered
            ? ReconcileArmAlertsAsync(
                _hostAlertPass,
                lane => lane == TriggerLane.Host,
                (alerts, failing, token) => alerts.ReconcilePooledAsync(failing, lanes.HostsPool, token),
                cancellationToken)
            : Task.CompletedTask;

    private async Task ReconcileArmAlertsAsync(
        ArmAlertPass pass,
        Func<TriggerLane, bool> inScope,
        Func<TriggerArmAlerts, IReadOnlyCollection<UnarmedTrigger>, CancellationToken, Task<bool>> reconcile,
        CancellationToken cancellationToken)
    {
        if (pass.TakeRereadRequest()) pass.Settled = false;
        var previous = pass.FailingAtLastPass;
        var oldEnough = _timeProvider.GetUtcNow() - ArmAlertMinimumAge;
        var failing = new List<UnarmedTrigger>();
        foreach (var (triggerId, failure) in _armFailures)
        {
            if (_armFailureOwners.TryGetValue(triggerId, out var owner) && inScope(owner.Lane))
                failing.Add(new UnarmedTrigger(triggerId, owner.AutomationId, owner.TriggerTypeId, failure,
                    previous?.Contains(triggerId) == true && owner.FirstFailedAtUtc <= oldEnough, owner.PoolId));
        }
        pass.FailingAtLastPass = failing.Select(trigger => trigger.TriggerId).ToHashSet();

        if (failing.Count == 0 && previous is { Count: 0 } && pass.Settled
            && ++pass.SettledSkips < ArmAlertSettledPassesBetweenReads)
            return;

        pass.Settled = false;
        pass.SettledSkips = 0;
        await using var scope = scopeFactory.CreateAsyncScope();
        var applied = await reconcile(scope.ServiceProvider.GetRequiredService<TriggerArmAlerts>(), failing, cancellationToken)
            .ConfigureAwait(false);
        pass.Settled = applied && failing.Count == 0;
    }

    private sealed class ArmAlertPass
    {
        private int _rereadRequested;

        public void RequestReread() => Volatile.Write(ref _rereadRequested, 1);

        public bool TakeRereadRequest() => Interlocked.Exchange(ref _rereadRequested, 0) == 1;

        public HashSet<Guid>? FailingAtLastPass { get; set; }

        public bool Settled { get; set; }

        public int SettledSkips { get; set; }

        public void Reset()
        {
            FailingAtLastPass = null;
            Settled = false;
            SettledSkips = 0;
        }
    }

    private sealed record ArmFailureOwner(
        string TriggerTypeId, Guid AutomationId, DateTimeOffset FirstFailedAtUtc, TriggerLane Lane, string? PoolId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipping trigger {TriggerId}; its previous start is still pending.")]
    private static partial void LogStartStillPending(ILogger logger, Guid triggerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Started trigger {TriggerId} ({TriggerTypeId}) for automation {AutomationId}.")]
    private static partial void LogTriggerStarted(ILogger logger, Guid triggerId, string triggerTypeId, Guid automationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Trigger {TriggerId} ({TriggerTypeId}) was built on a permission grant that changed while it started; arming it again.")]
    private static partial void LogTriggerRearmedAfterGrantChange(ILogger logger, Guid triggerId, string triggerTypeId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Abandoned trigger {TriggerId} start finished with an exception.")]
    private static partial void LogAbandonedStartFailed(ILogger logger, Exception exception, Guid triggerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Automation {AutomationId} did not run: its workflow's owner may not view device {DeviceId}, so trigger {TriggerId} on it does not fire. Logged once until the owner can view the device again.")]
    private static partial void LogHiddenDeviceBlocksFire(ILogger logger, Guid automationId, Guid deviceId, Guid triggerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Trigger {TriggerId} ({TriggerTypeId}) waits for the pool {PoolId}, which is {Absence}. It is armed when the pool is back.")]
    private static partial void LogTriggerWaitsForPool(ILogger logger, Guid triggerId, string triggerTypeId, string poolId, string absence);

    [LoggerMessage(Level = LogLevel.Information, Message = "Trigger {TriggerId} ({TriggerTypeId}) was refused: {Refusal} The replica that hosts the pool arms it.")]
    private static partial void LogTriggerRefusedByNonHost(ILogger logger, Guid triggerId, string triggerTypeId, string refusal);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Trigger {TriggerId} still waits for the pool {PoolId}, which is {Absence}.")]
    private static partial void LogTriggerStillWaitsForPool(ILogger logger, Guid triggerId, string poolId, string absence);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopped trigger {TriggerId}.")]
    private static partial void LogTriggerStopped(ILogger logger, Guid triggerId);
}
