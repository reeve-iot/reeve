using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Reeve.Application.Plugins;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.Infrastructure.Workloads.PluginRoll;

namespace Reeve.Infrastructure.Plugins;

using RunningEntry = (Reeve.PluginAbstractions.IReevePlugin Plugin, InfrastructureDeviceEventSink EventSink, string PluginTypeId, string AssemblyPath, Reeve.PluginAbstractions.IPluginFactory Factory, Reeve.PluginAbstractions.IPluginHostServices HostServices, long Incarnation);

public sealed partial class PluginInstanceManager
{
    internal enum LaneRequestKind { Start, Restart, Stop, Reload, ReloadForGrant, ReloadForPool, Forget }
    internal readonly record struct CallExit(CallResult Result, ExceptionDispatchInfo? Failure, bool Abandoned = false)
    {
        internal static CallExit Abandon() => new(new CallResult.Cancelled(), null, true);
    }
    internal enum StartRequest { Enqueued, Joined, Answered }

    internal sealed class LaneOperation
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenSource _start;
        private readonly CancellationToken _hostStopping;
        private readonly System.Threading.Lock _registrationGate = new();
        private int _superseded;
        private bool _completed;

        internal LaneOperation(LaneRequestKind kind, PluginEffectiveGrant? grant = null, string? poolId = null, CancellationToken hostStopping = default)
        {
            Kind = kind;
            Grant = grant;
            PoolId = poolId;
            _hostStopping = hostStopping;
            _start = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        }

        internal LaneRequestKind Kind { get; }
        internal PluginEffectiveGrant? Grant { get; }
        internal string? PoolId { get; }
        internal CancellationToken StopToken => _stop.Token;
        internal CancellationToken StartToken => _start.Token;
        internal bool Superseded => Volatile.Read(ref _superseded) != 0;
        internal long? ReadSeq { get; set; }
        internal long? ReadRevision { get; set; }
        internal bool StartHalfBegan { get; set; }
        internal RunningEntry? Detached { get; set; }
        private CancellationTokenRegistration? _callerRegistration;
        internal TaskCompletionSource<LaneOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool MayStart => !Superseded && !_hostStopping.IsCancellationRequested && !StartToken.IsCancellationRequested;
        internal bool MayPublish => MayStart;
        internal void MarkSuperseded() => Volatile.Write(ref _superseded, 1);
        internal void CancelStart() { try { _start.Cancel(); } catch (ObjectDisposedException) { } }
        internal void CancelAll() { try { _stop.Cancel(); } catch (ObjectDisposedException) { } }
        internal RunningEntry? TakeDetached() { var detached = Detached; Detached = null; return detached; }
        internal void RegisterCaller(CancellationToken token)
        {
            if (!token.CanBeCanceled)
                return;
            var registration = token.Register(CancelAll);
            lock (_registrationGate)
            {
                if (_completed)
                    registration.Dispose();
                else
                    _callerRegistration = registration;
            }
        }
        internal void DisposeCallerRegistration()
        {
            lock (_registrationGate)
            {
                _callerRegistration?.Dispose();
                _callerRegistration = null;
            }
        }
        internal void Complete(LaneOutcome exit)
        {
            lock (_registrationGate)
            {
                _completed = true;
                var registration = _callerRegistration;
                _callerRegistration = null;
                Completion.TrySetResult(exit);
                registration?.Dispose();
            }
        }
    }

    internal sealed class InstanceLane
    {
        internal object Gate { get; } = new();
        internal Task Tail { get; set; } = Task.CompletedTask;
        internal List<LaneOperation> Pending { get; } = [];
        internal LaneOperation? JoinableStart()
        {
            var last = Pending.LastOrDefault();
            return last is { MayStart: true } && (last.Kind is LaneRequestKind.Start or LaneRequestKind.Restart)
                ? last
                : null;
        }
        internal List<LaneOperation> SupersedeAll()
        {
            foreach (var operation in Pending)
                operation.MarkSuperseded();
            return [.. Pending];
        }
        internal bool HasStartReadOlderThan(long passReadSeq, long storedRevision) => Pending.Any(op =>
            !op.Superseded && (op.Kind is LaneRequestKind.Start or LaneRequestKind.Restart or LaneRequestKind.Reload or LaneRequestKind.ReloadForGrant or LaneRequestKind.ReloadForPool) && op.ReadSeq is { } seq
            && (op.ReadRevision is { } revision ? revision < storedRevision : seq < passReadSeq));
        internal bool HasStartReadBefore(long passReadSeq) => Pending.Any(op =>
            !op.Superseded && (op.Kind is LaneRequestKind.Start or LaneRequestKind.Restart or LaneRequestKind.Reload or LaneRequestKind.ReloadForGrant or LaneRequestKind.ReloadForPool) && op.ReadSeq is { } seq && seq < passReadSeq);
    }

    private readonly ConcurrentDictionary<Guid, InstanceLane> lanes = new();

    private InstanceLane LaneOf(Guid id) => lanes.GetOrAdd(id, static _ => new InstanceLane());

    private LaneOutcome DirectOutcome(LaneRequestKind kind, CallResult result)
    {
        var stoppingNow = IsStopping;
        return new(kind, Finish(result, stoppingNow), null, false, false, stoppingNow, false);
    }

    internal (StartRequest How, Task<LaneOutcome> Completion) RequestStart(Guid id, CancellationToken caller = default)
    {
        var lane = LaneOf(id);
        LaneOperation operation;
        Task<LaneOutcome> completion;
        lock (lane.Gate)
        {
            if (lane.JoinableStart() is { } joinable)
                return (StartRequest.Joined, joinable.Completion.Task);
            if (lane.Pending.Count == 0 && runningPlugins.ContainsKey(id))
            {
                logger.LogWarning("Plugin instance {InstanceId} is already running.", id);
                return (StartRequest.Answered, Task.FromResult(DirectOutcome(LaneRequestKind.Start, new CallResult.Ok(RunningVersionOf(id)))));
            }
            operation = new LaneOperation(LaneRequestKind.Start, hostStopping: StoppingToken);
            operation.RegisterCaller(caller);
            completion = Enqueue(id, lane, operation);
        }
        return (StartRequest.Enqueued, completion);
    }

    internal Task<LaneOutcome> RequestRestart(Guid id, CancellationToken caller = default)
    {
        recoveryBackoff.Reset(id);
        var lane = LaneOf(id);
        List<LaneOperation> superseded;
        LaneOperation operation;
        Task<LaneOutcome> completion;
        lock (lane.Gate)
        {
            superseded = lane.SupersedeAll();
            operation = new LaneOperation(LaneRequestKind.Restart, hostStopping: StoppingToken) { Detached = Detach(id) };
            operation.RegisterCaller(caller);
            completion = Enqueue(id, lane, operation);
        }
        foreach (var previous in superseded) previous.CancelStart();
        return completion;
    }

    internal Task<LaneOutcome> RequestStop(Guid id, CancellationToken caller = default)
    {
        var lane = LaneOf(id);
        List<LaneOperation> superseded;
        LaneOperation operation;
        Task<LaneOutcome> completion;
        lock (lane.Gate)
        {
            superseded = lane.SupersedeAll();
            operation = new LaneOperation(LaneRequestKind.Stop, hostStopping: StoppingToken) { Detached = Detach(id) };
            operation.RegisterCaller(caller);
            completion = Enqueue(id, lane, operation);
        }
        foreach (var previous in superseded) previous.CancelStart();
        return completion;
    }

    internal Task<LaneOutcome> RequestReload(Guid id, CancellationToken caller = default)
    {
        recoveryBackoff.Reset(id);
        var lane = LaneOf(id);
        LaneOperation operation;
        Task<LaneOutcome> completion;
        lock (lane.Gate)
        {
            operation = new LaneOperation(LaneRequestKind.Reload, hostStopping: StoppingToken);
            operation.RegisterCaller(caller);
            completion = Enqueue(id, lane, operation);
        }
        return completion;
    }

    internal (bool Scheduled, Task<LaneOutcome> Completion) RequestReloadForGrant(Guid id, PluginEffectiveGrant current)
    {
        var lane = LaneOf(id);
        LaneOperation operation;
        Task<LaneOutcome> completion;
        lock (lane.Gate)
        {
            if (lane.Pending.Any(op => !op.Superseded && op.Kind == LaneRequestKind.ReloadForGrant
                && op.Grant is { } grant && grant.Matches(current)))
                return (false, Task.FromResult(DirectOutcome(LaneRequestKind.ReloadForGrant, new CallResult.NotApplicable())));
            if (lane.Pending.Count == 0 && !runningPlugins.ContainsKey(id))
                return (false, Task.FromResult(DirectOutcome(LaneRequestKind.ReloadForGrant, new CallResult.NotApplicable())));
            operation = new LaneOperation(LaneRequestKind.ReloadForGrant, current, hostStopping: StoppingToken);
            completion = Enqueue(id, lane, operation);
        }
        return (true, completion);
    }

    internal (bool Scheduled, Task<LaneOutcome> Completion) RequestReloadForPool(Guid id, string assignedPoolId)
    {
        var lane = LaneOf(id);
        LaneOperation operation;
        Task<LaneOutcome> completion;
        lock (lane.Gate)
        {
            if (lane.Pending.FirstOrDefault(op => !op.Superseded && op.Kind == LaneRequestKind.ReloadForPool
                && string.Equals(op.PoolId, assignedPoolId, StringComparison.Ordinal)) is { } pending)
                return (false, pending.Completion.Task);
            if (lane.Pending.Count == 0 && !runningPlugins.ContainsKey(id))
                return (false, Task.FromResult(DirectOutcome(LaneRequestKind.ReloadForPool, new CallResult.NotApplicable())));
            operation = new LaneOperation(LaneRequestKind.ReloadForPool, poolId: assignedPoolId, hostStopping: StoppingToken);
            completion = Enqueue(id, lane, operation);
        }
        return (true, completion);
    }

    internal Task<LaneOutcome> RequestForget(Guid id, CancellationToken caller = default)
    {
        var lane = LaneOf(id);
        LaneOperation operation;
        Task<LaneOutcome> completion;
        lock (lane.Gate)
        {
            operation = new LaneOperation(LaneRequestKind.Forget, hostStopping: StoppingToken);
            operation.RegisterCaller(caller);
            completion = Enqueue(id, lane, operation);
        }
        return completion;
    }

    internal (bool Scheduled, Task<LaneOutcome> Completion) RequestRestartIfBehind(Guid id, long storedRevision, long passReadSeq)
    {
        var lane = LaneOf(id);
        List<LaneOperation>? superseded = null;
        LaneOperation? operation = null;
        Task<LaneOutcome> completion;
        lock (lane.Gate)
        {
            var behind = instanceRevisions.TryGetValue(id, out var running) && running.ConfigRevision < storedRevision
                || lane.HasStartReadOlderThan(passReadSeq, storedRevision);
            if (!behind)
                return (false, Task.FromResult(DirectOutcome(LaneRequestKind.Restart, new CallResult.NotApplicable())));
            superseded = lane.SupersedeAll();
            operation = new LaneOperation(LaneRequestKind.Restart, hostStopping: StoppingToken) { Detached = Detach(id) };
            completion = Enqueue(id, lane, operation);
        }
        foreach (var previous in superseded) previous.CancelStart();
        return (true, completion);
    }

    internal (bool Scheduled, Task<LaneOutcome> Completion) RequestStopIfStale(Guid id, long passReadSeq)
    {
        var lane = LaneOf(id);
        List<LaneOperation>? superseded = null;
        LaneOperation? operation = null;
        Task<LaneOutcome> completion;
        bool scheduled;
        lock (lane.Gate)
        {
            var stale = (runningPlugins.ContainsKey(id)
                    && (!instanceRevisions.TryGetValue(id, out var running) || running.ReadSeq < passReadSeq))
                || lane.HasStartReadBefore(passReadSeq);
            if (!stale)
            {
                if (runningPlugins.ContainsKey(id) || lane.Pending.Count > 0)
                    return (false, Task.FromResult(DirectOutcome(LaneRequestKind.Stop, new CallResult.NotApplicable())));
                operation = new LaneOperation(LaneRequestKind.Stop, hostStopping: StoppingToken);
                completion = Enqueue(id, lane, operation);
                scheduled = false;
            }
            else
            {
                superseded = lane.SupersedeAll();
                operation = new LaneOperation(LaneRequestKind.Stop, hostStopping: StoppingToken) { Detached = Detach(id) };
                completion = Enqueue(id, lane, operation);
                scheduled = true;
            }
        }
        if (superseded is not null)
            foreach (var previous in superseded) previous.CancelStart();
        return (scheduled, completion);
    }

    internal async Task SettledAsync(Guid id)
    {
        var lane = LaneOf(id);
        while (true)
        {
            Task tail;
            lock (lane.Gate)
            {
                if (lane.Pending.Count == 0)
                    return;
                tail = lane.Tail;
            }
            await tail.ConfigureAwait(false);
        }
    }

    private Task<LaneOutcome> Enqueue(Guid id, InstanceLane lane, LaneOperation operation)
    {
        lane.Pending.Add(operation);
        var previous = lane.Tail;
        var turn = PluginRollAmbientTurn.Current;
        var trace = Activity.Current?.Context;
        lane.Tail = RunDetached(() => RunOperationAsync(id, lane, operation, previous, turn, trace));
        return operation.Completion.Task;
    }

    private static Task RunDetached(Func<Task> work)
    {
        if (ExecutionContext.IsFlowSuppressed())
            return Task.Run(work);
        using (ExecutionContext.SuppressFlow())
            return Task.Run(work);
    }

    internal RunningEntry? Detach(Guid id)
    {
        runningPlugins.TryRemove(id, out var entry);
        instanceGrantedCodes.TryRemove(id, out _);
        instanceGrantSnapshots.TryRemove(id, out _);
        instanceRevisions.TryRemove(id, out _);
        if (entry.Plugin is null)
            return null;
        return entry;
    }

    internal bool TryPublish(Guid id, InstanceLane lane, LaneOperation operation, RunningEntry entry,
        IReadOnlyCollection<string> granted, PluginGrantSnapshot? snapshot, RunningInstanceRevision revision, Reeve.Cluster.IGeneration? builtOn) =>
        generationGuard.TryRegister(id, builtOn, () =>
        {
            lock (lane.Gate)
            {
                if (!operation.MayPublish)
                    return false;
                if (runningPlugins.TryGetValue(id, out var incumbent) && !ReferenceEquals(incumbent.Plugin, entry.Plugin))
                {
                    logger.LogError("Plugin instance {InstanceId} already has a running copy, so a second start is refused.", id);
                    return false;
                }
                runningPlugins[id] = entry;
                instanceGrantedCodes[id] = granted;
                if (snapshot is not null)
                    instanceGrantSnapshots[id] = snapshot;
                else
                    instanceGrantSnapshots.TryRemove(id, out _);
                instanceRevisions[id] = revision;
                return true;
            }
        });

    private async Task RunOperationAsync(
        Guid id, InstanceLane lane, LaneOperation operation, Task previous, PluginRollTurnHandle? turn, ActivityContext? trace)
    {
        if (turn is not null)
            PluginRollAmbientTurn.Adopt(turn);
        using var activity = PluginLaneTelemetry.Source.StartActivity(
            "plugin.instance." + operation.Kind.ToString().ToLowerInvariant(), ActivityKind.Internal, parentContext: default,
            tags: [new("reeve.plugin.instance_id", id.ToString())],
            links: trace is { } link ? [new ActivityLink(link)] : null);
        var exit = CallExit.Abandon();
        CancellationTokenRegistration stopping = default;
        try
        {
            stopping = StoppingToken.Register(operation.CancelStart);
            await previous.ConfigureAwait(false);
            exit = await ExecuteAsync(id, lane, operation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            exit = await ExitAfterFailureAsync(id, operation, ex).ConfigureAwait(false);
        }
        finally
        {
            await stopping.DisposeAsync().ConfigureAwait(false);
            operation.DisposeCallerRegistration();
            var stoppingNow = IsStopping;
            var outcome = new LaneOutcome(operation.Kind,
                Finish(exit.Result, stoppingNow),
                exit.Failure,
                exit.Abandoned,
                operation.StopToken.IsCancellationRequested,
                stoppingNow,
                operation.StartHalfBegan);
            PluginLaneTelemetry.End(activity, outcome.Result);
            lock (lane.Gate)
            {
                lane.Pending.Remove(operation);
                operation.Complete(outcome);
            }
        }
    }

    private async Task<CallExit> ExitAfterFailureAsync(Guid id, LaneOperation operation, Exception ex)
    {
        var detached = operation.TakeDetached();
        if (detached is { } entry)
        {
            try { await StopCoreAsync(id, entry, operation.StopToken).ConfigureAwait(false); }
            catch (Exception stopEx) { logger.LogError(stopEx, "Stopping the detached plugin instance {InstanceId} after failure failed", id); }
        }
        if (ex is OperationCanceledException && (operation.StartToken.IsCancellationRequested || IsStopping))
            return CallExit.Abandon();

        logger.LogError(ex, "The {Kind} of plugin instance {InstanceId} failed unexpectedly", operation.Kind, id);
        var pluginTypeId = detached?.PluginTypeId ?? LocalPluginTypeId(id)
            ?? (faultedPlugins.TryGetValue(id, out var standingFault) ? standingFault.PluginTypeId : null)
            ?? runtimeRecords.Get(id)?.PluginTypeId ?? string.Empty;
        faultedPlugins[id] = new StandingFault(pluginTypeId, ex.Message);
        if (pluginTypeId.Length == 0)
            return new CallExit(new CallResult.Failed(ex.Message, null), ExceptionDispatchInfo.Capture(ex));

        try { return Faulted(id, pluginTypeId, null, null, ex.Message) with { Failure = ExceptionDispatchInfo.Capture(ex) }; }
        catch (Exception recordEx)
        {
            logger.LogWarning(recordEx, "Recording the failed {Kind} of plugin instance {InstanceId} failed", operation.Kind, id);
            return new CallExit(new CallResult.Failed(ex.Message, null), ExceptionDispatchInfo.Capture(ex));
        }
    }

    private Task<CallExit> ExecuteAsync(Guid id, InstanceLane lane, LaneOperation operation) =>
        operation.Kind != LaneRequestKind.Forget && OwnedBySupervisor(id) ? SupervisedExitAsync(id, operation) : ExecuteInProcessAsync(id, lane, operation);

    private async Task<CallExit> SupervisedExitAsync(Guid id, LaneOperation operation)
    {
        EnsurePooledInstances();
        return operation.Kind switch
        {
            LaneRequestKind.Start => await SupervisedStartAsync(id, operation.StartToken).ConfigureAwait(false),
            LaneRequestKind.Restart or LaneRequestKind.Reload => SupervisedExitOf(id, await OperateSupervisedAsync(id, PoolOperationKind.Reload, operation.StartToken).ConfigureAwait(false), PoolOperationKind.Reload),
            LaneRequestKind.Stop => SupervisedExitOf(id, await OperateSupervisedAsync(id, PoolOperationKind.Stop, operation.StopToken).ConfigureAwait(false), PoolOperationKind.Stop),
            LaneRequestKind.ReloadForGrant or LaneRequestKind.ReloadForPool => new CallExit(new CallResult.NotApplicable(), null),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
    }

    private Task<PoolOperation> OperateSupervisedAsync(Guid id, PoolOperationKind kind, CancellationToken cancellationToken) =>
        pooledInstances!.OperateAsync(id, kind, cancellationToken);

    private async Task<CallExit> SupervisedStartAsync(Guid id, CancellationToken cancellationToken) =>
        await pooledInstances!.WhenStartedAsync(id, PluginLifecycleCall.Budget, cancellationToken).ConfigureAwait(false) switch
        {
            PooledStart.Running => new CallExit(new CallResult.Ok(null), null),
            PooledStart.Failed failed => FailedSupervised(PoolOperationKind.Start, failed.Fault.Message, new InvalidOperationException(failed.Fault.Message)),
            PooledStart.Unconfirmed => StartUnconfirmed(id),
            var other => throw new InvalidOperationException($"The pooled start {other.GetType().Name} is not a known case."),
        };

    private static CallExit StartUnconfirmed(Guid id)
    {
        var reason = $"Plugin instance {id} did not run in its pool within {PluginLifecycleCall.Budget.TotalSeconds:0} seconds; its pool supervisor carries on.";
        return FailedSupervised(PoolOperationKind.Start, reason, new PluginOperationUnconfirmedException(reason));
    }

    private static CallExit SupervisedExitOf(Guid id, PoolOperation answer, PoolOperationKind kind) => (answer, kind) switch
    {
        (PoolOperation.Accepted, PoolOperationKind.Stop) => new CallExit(new CallResult.Stopped(), null),
        (PoolOperation.Accepted, _) => new CallExit(new CallResult.Ok(null), null),
        (PoolOperation.NotPlaced, PoolOperationKind.Stop) => new CallExit(new CallResult.Stopped(), null),
        (PoolOperation.Refused { Code: OperatorCodes.NotRunning }, _) => new CallExit(new CallResult.Gone(), ExceptionDispatchInfo.Capture(new PluginInstanceNotRunningException(id))),
        (PoolOperation.Refused refused, PoolOperationKind.Stop) => FailedSupervised(kind, refused.Message, new PluginOperationUnconfirmedException(refused.Message)),
        (PoolOperation.Refused refused, _) => FailedSupervised(kind, refused.Message, new InvalidOperationException(refused.Message)),
        (PoolOperation.Unconfirmed unconfirmed, _) => FailedSupervised(kind, unconfirmed.Reason, new PluginOperationUnconfirmedException(unconfirmed.Reason)),
        (PoolOperation.NotPlaced notPlaced, _) => FailedSupervised(kind, notPlaced.Reason, new InvalidOperationException(notPlaced.Reason)),
        (PoolOperation.Unreachable unreachable, _) => FailedSupervised(kind, unreachable.Reason, new PluginPoolUnreachableException(unreachable.Reason)),
        _ => throw new InvalidOperationException($"The pool operation answer {answer.GetType().Name} is not a known case."),
    };

    private static CallExit FailedSupervised(PoolOperationKind kind, string reason, Exception failure) => new(
        kind == PoolOperationKind.Stop ? new CallResult.FailedToStop(reason, null) : new CallResult.Failed(reason, null),
        ExceptionDispatchInfo.Capture(failure));

    private Task<CallExit> ExecuteInProcessAsync(Guid id, InstanceLane lane, LaneOperation operation) => operation.Kind switch
    {
        LaneRequestKind.Start => operation.MayStart
            ? StartInstanceInternalAsync(id, lane, operation)
            : Task.FromResult(CallExit.Abandon()),
        LaneRequestKind.Restart => RestartBodyAsync(id, lane, operation),
        LaneRequestKind.Stop => StopDetachedAsync(id, operation),
        LaneRequestKind.Reload => ReloadPluginInstanceCoreAsync(id, lane, operation),
        LaneRequestKind.ReloadForGrant => ReloadForGrantBodyAsync(id, lane, operation),
        LaneRequestKind.ReloadForPool => ReloadForPoolBodyAsync(id, lane, operation),
        LaneRequestKind.Forget => ForgetBodyAsync(id, operation),
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    private async Task<CallExit> StopDetachedAsync(Guid id, LaneOperation operation)
    {
        var detached = operation.TakeDetached();
        return await StopCoreAsync(id, detached, operation.StopToken).ConfigureAwait(false);
    }

    private async Task<CallExit> ReloadForGrantBodyAsync(Guid id, InstanceLane lane, LaneOperation operation)
    {
        if (!operation.MayStart)
            return CallExit.Abandon();
        return instanceGrantSnapshots.TryGetValue(id, out var held) && !GrantSnapshotMatches(held, operation.Grant!)
            ? await ReloadPluginInstanceCoreAsync(id, lane, operation).ConfigureAwait(false)
            : new CallExit(new CallResult.NotApplicable(), null);
    }

    private async Task<CallExit> ReloadForPoolBodyAsync(Guid id, InstanceLane lane, LaneOperation operation)
    {
        if (!operation.MayStart)
            return CallExit.Abandon();
        return runningPlugins.TryGetValue(id, out var running)
            && running.Plugin is Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPlugin pooled
            && pooled.AssignedElsewhere() is not null
            ? await ReloadPluginInstanceCoreAsync(id, lane, operation).ConfigureAwait(false)
            : new CallExit(new CallResult.NotApplicable(), null);
    }

    private async Task<CallExit> ForgetBodyAsync(Guid id, LaneOperation operation)
    {
        if (operation.StopToken.IsCancellationRequested)
            return CallExit.Abandon();
        if (!runningPlugins.ContainsKey(id))
        {
            await WorkloadIngestion.ForgetAsync(id).ConfigureAwait(false);
            runtimeRecords.Remove(id);
        }
        return new CallExit(new CallResult.NotApplicable(), null);
    }
}
