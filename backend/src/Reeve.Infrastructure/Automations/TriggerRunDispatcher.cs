using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Automations;

public sealed partial class TriggerRunDispatcher : IHostedService, IDisposable
{
    internal const int NotificationWorkers = 2;

    internal static readonly TimeSpan RequeueGrace = TimeSpan.FromMilliseconds(250);

    private static readonly ActivitySource RunSource = new(WorkflowTelemetryNames.ActivitySource);

    private readonly DomainMetrics _metrics;
    private readonly ILogger<TriggerRunDispatcher> _logger;
    private readonly int _maxConcurrent;
    private readonly int _queueCapacity;
    private readonly TimeProvider _time;

    private readonly TimeSpan _admissionOrderWait;

    [SingleNodeState("Runs queued or executing on this replica only. Clustered fire de-duplication happens before waiter notification; the run lock and run budget are decided by the workflow engine at admission.")]
    private readonly Channel<WorkItem> _runs;

    [SingleNodeState("Waiter notifications queued on this replica only. Each one only asks the shared store which waits the fire satisfies, and the resume itself is claimed by a compare-and-swap in Postgres.")]
    private readonly Channel<WorkItem> _notifications;

    private readonly CancellationTokenSource _stopping;

    [SingleNodeState("One replica's fires of one automation, in queue order. The ordering ticket is minted at enqueue; the clustered claim happens later.")]
    private readonly Dictionary<Guid, AdmissionTicket> _chains = [];

    private readonly Lock _chainLock = new();
    private readonly Lock _idleLock = new();
    private TaskCompletionSource _idle = CompletedIdle();
    private volatile bool _closed;
    private int _pending;
    private int _busyRuns;
    private long _finished;
    private long _dropped;
    private long _unorderedFullLane;
    private long _unorderedWindow;
    private long _claimedFireDropped;
    private Task[] _workers = [];

    public TriggerRunDispatcher(
        IOptions<TriggerRunOptions> options,
        DomainMetrics metrics,
        ILogger<TriggerRunDispatcher> logger,
        TimeProvider? timeProvider = null)
    {
        _metrics = metrics;
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _maxConcurrent = options.Value.MaxConcurrent;
        _queueCapacity = options.Value.QueueCapacity;
        _admissionOrderWait = TimeSpan.FromSeconds(options.Value.AdmissionOrderWaitSeconds);

        _runs = CreateLane(_queueCapacity, _maxConcurrent);
        _notifications = CreateLane(_queueCapacity, NotificationWorkers);
        _stopping = new CancellationTokenSource();
    }

    public bool TryEnqueueFire(
        Guid automationId,
        Guid triggerId,
        Func<CancellationToken, Task> notifyWaiters,
        QueuedRun run)
    {
        var item = new WorkItem(automationId, triggerId, null, notifyWaiters, run, Activity.Current?.Context, NextTicket(automationId));
        return TryWrite(_notifications, item, DomainMetrics.TriggerRunDropReason.NotificationQueueFull);
    }

    public bool TryEnqueueFire(
        Guid automationId,
        Guid triggerId,
        Func<CancellationToken, Task<bool>> claim,
        Func<CancellationToken, Task> notifyWaiters,
        QueuedRun run)
    {
        var item = new WorkItem(automationId, triggerId, claim, notifyWaiters, run, Activity.Current?.Context, NextTicket(automationId));
        return TryWrite(_notifications, item, DomainMetrics.TriggerRunDropReason.NotificationQueueFull);
    }

    public bool TryEnqueue(Guid automationId, Guid triggerId, Func<CancellationToken, Task> run) =>
        TryWrite(
            _runs,
            new WorkItem(automationId, triggerId, null, null, (_, ct) => run(ct), Activity.Current?.Context, null),
            DomainMetrics.TriggerRunDropReason.QueueFull);

    public bool TryEnqueueOnFreeWorker(Guid automationId, Guid triggerId, Func<CancellationToken, Task> run) =>
        Volatile.Read(ref _busyRuns) + _runs.Reader.Count < _maxConcurrent && TryEnqueue(automationId, triggerId, run);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var runWorkers = Enumerable.Range(0, _maxConcurrent)
            .Select(_ => Task.Run(() => WorkerLoopAsync(_runs.Reader, item => RunAsync(item)), CancellationToken.None));
        var notificationWorkers = Enumerable.Range(0, NotificationWorkers)
            .Select(_ => Task.Run(() => WorkerLoopAsync(_notifications.Reader, NotifyAsync), CancellationToken.None));
        _workers = runWorkers.Concat(notificationWorkers).ToArray();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _closed = true;
        _notifications.Writer.TryComplete();
        _runs.Writer.TryComplete();
        await _stopping.CancelAsync();

        try
        {
            await Task.WhenAll(_workers).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Trigger run shutdown budget was exhausted; {Pending} run(s) were abandoned.",
                Volatile.Read(ref _pending));
        }
    }

    internal Task WhenIdleAsync(CancellationToken cancellationToken)
    {
        lock (_idleLock)
        {
            return _idle.Task.WaitAsync(cancellationToken);
        }
    }

    internal long FinishedItems => Volatile.Read(ref _finished);

    internal int QueuedRuns => _runs.Reader.Count;

    public void Dispose()
    {
        _closed = true;
        _notifications.Writer.TryComplete();
        _runs.Writer.TryComplete();
        _stopping.Cancel();
    }

    private static Channel<WorkItem> CreateLane(int capacity, int readers) =>
        Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = readers == 1,
            SingleWriter = false,
        });

    private bool TryWrite(Channel<WorkItem> lane, WorkItem item, string fullReason)
    {
        if (_closed)
        {
            ReleaseTicket(item);
            RecordDrop(item, DomainMetrics.TriggerRunDropReason.ShuttingDown);
            return false;
        }

        MarkPending();
        if (lane.Writer.TryWrite(item))
        {
            return true;
        }

        ReleaseTicket(item);
        MarkDone();
        RecordDrop(item, _closed ? DomainMetrics.TriggerRunDropReason.ShuttingDown : fullReason);
        return false;
    }

    private async Task WorkerLoopAsync(ChannelReader<WorkItem> reader, Func<WorkItem, Task> process)
    {
        var discarded = 0;
        try
        {
            while (await reader.WaitToReadAsync(_stopping.Token))
            {
                while (reader.TryRead(out var item))
                {
                    if (_stopping.IsCancellationRequested)
                    {
                        Discard(item);
                        discarded++;
                        continue;
                    }

                    try
                    {
                        await process(item);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "A trigger run worker failed outside the run it was handling.");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }

        while (reader.TryRead(out var left))
        {
            Discard(left);
            discarded++;
        }

        if (discarded > 0)
        {
            LogShutdownDiscardedFires(_logger, discarded);
        }
    }

    private async Task NotifyAsync(WorkItem item)
    {
        var dispatch = true;
        try
        {
            if (_closed)
            {
                dispatch = false;
                RecordDrop(item, DomainMetrics.TriggerRunDropReason.ShuttingDown);
                ReleaseTicket(item);
                return;
            }
            if (item.Claim is not null && (!_runs.Reader.CanCount || _runs.Reader.Count >= _queueCapacity))
            {
                dispatch = false;
                ReleaseTicket(item);
                RecordDrop(item, DomainMetrics.TriggerRunDropReason.QueueFull);
                return;
            }
            if (item.Claim is not null && !await item.Claim(_stopping.Token))
            {
                dispatch = false;
                LogFireClaimLost(_logger, item.TriggerId, item.AutomationId);
                ReleaseTicket(item);
                return;
            }
            await item.Notify!(_stopping.Token);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            dispatch = false;
            ReleaseTicket(item);
            RecordDrop(item, DomainMetrics.TriggerRunDropReason.ShuttingDown);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Notifying waiters of trigger {TriggerId} of automation {AutomationId} failed; its run still starts.",
                item.TriggerId, item.AutomationId);
        }
        finally
        {
            if (dispatch)
            {
                await EnqueueRunAsync(item);
            }
            MarkDone();
        }
    }

    private async Task EnqueueRunAsync(WorkItem item)
    {
        var runItem = item with { Claim = null, Notify = null };
        MarkPending();
        var queued = !_closed && _runs.Writer.TryWrite(runItem);
        for (var elapsed = 0; !queued && item.Claim is not null && !_closed && elapsed < 250; elapsed += 25)
        {
            try { await Task.Delay(TimeSpan.FromMilliseconds(25), _time, _stopping.Token); }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { break; }
            queued = !_closed && _runs.Writer.TryWrite(runItem);
        }
        if (!queued)
        {
            MarkDone();
            if (item.Claim is not null && !_closed)
            {
                var total = Interlocked.Increment(ref _claimedFireDropped);
                if (total % 100 == 1)
                {
                    _logger.LogWarning("Trigger {TriggerId} of automation {AutomationId} claimed a fire but the run lane rejected it; dropping it ({Total} so far).", item.TriggerId, item.AutomationId, total);
                }
            }
            RecordDrop(item, _closed ? DomainMetrics.TriggerRunDropReason.ShuttingDown : DomainMetrics.TriggerRunDropReason.QueueFull);
            ReleaseTicket(item);
        }
    }

    private async Task RunAsync(WorkItem item)
    {
        var requeued = false;
        var laneWasFull = false;
        Interlocked.Increment(ref _busyRuns);
        try
        {
            var gate = await WaitForPredecessorAsync(item);

            if (gate is AdmissionGate.Requeue)
            {
                if (_runs.Writer.TryWrite(item))
                {
                    requeued = true;
                    return;
                }

                laneWasFull = !_closed;
                gate = _closed ? AdmissionGate.Stopping : AdmissionGate.Unordered;
            }

            if (gate is AdmissionGate.Stopping)
            {
                _metrics.RecordTriggerRunDropped(DomainMetrics.TriggerRunDropReason.ShuttingDown);
                return;
            }

            if (gate is AdmissionGate.Unordered)
            {
                RecordUnordered(item, laneWasFull);
            }

            using var activity = item.Parent is { } parent
                ? RunSource.StartActivity("trigger.run", ActivityKind.Internal, parent)
                : RunSource.StartActivity("trigger.run", ActivityKind.Internal);
            activity?.SetTag("automation.id", item.AutomationId.ToString());
            activity?.SetTag("trigger.id", item.TriggerId.ToString());
            try
            {
                await item.Run!(() => ReleaseTicket(item), _stopping.Token);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Queued run for trigger {TriggerId} of automation {AutomationId} failed.",
                    item.TriggerId, item.AutomationId);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _busyRuns);
            if (!requeued)
            {
                ReleaseTicket(item);
                MarkDone();
            }
        }
    }

    private AdmissionTicket NextTicket(Guid automationId)
    {
        lock (_chainLock)
        {
            var predecessor = _chains.TryGetValue(automationId, out var tail) ? tail.Released : Task.CompletedTask;
            var ticket = new AdmissionTicket(predecessor);
            _chains[automationId] = ticket;
            return ticket;
        }
    }

    private void ReleaseTicket(WorkItem item)
    {
        if (item.Ticket is not { } ticket)
        {
            return;
        }

        ticket.Release();
        lock (_chainLock)
        {
            if (_chains.TryGetValue(item.AutomationId, out var tail) && tail.Released.IsCompleted)
            {
                _chains.Remove(item.AutomationId);
            }
        }
    }

    private async Task<AdmissionGate> WaitForPredecessorAsync(WorkItem item)
    {
        if (item.Ticket is not { Predecessor: { IsCompleted: false } predecessor } ticket)
        {
            return AdmissionGate.Proceed;
        }

        ticket.WaitingSince ??= _time.GetTimestamp();
        try
        {
            await predecessor.WaitAsync(RequeueGrace, _time, _stopping.Token);
            return AdmissionGate.Proceed;
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return AdmissionGate.Stopping;
        }
        catch (TimeoutException)
        {
        }

        if (_time.GetElapsedTime(ticket.WaitingSince.Value) < _admissionOrderWait)
        {
            return AdmissionGate.Requeue;
        }

        return AdmissionGate.Unordered;
    }

    private void RecordUnordered(WorkItem item, bool laneWasFull)
    {
        _metrics.RecordTriggerRunUnordered();
        var total = laneWasFull
            ? Interlocked.Increment(ref _unorderedFullLane)
            : Interlocked.Increment(ref _unorderedWindow);
        if (total % 100 != 1)
        {
            return;
        }

        if (laneWasFull)
        {
            _logger.LogWarning(
                "The run queue was full when the run of trigger {TriggerId} of automation {AutomationId} tried "
                + "to give its worker back, so it went ahead without waiting for the fire queued before it "
                + "({Total} so far). Raise Automations:TriggerRuns:QueueCapacity.",
                item.TriggerId, item.AutomationId, total);
            return;
        }

        _logger.LogWarning(
            "The fire queued before trigger {TriggerId} of automation {AutomationId} was not admitted within "
            + "{Seconds}s, so this run went ahead unordered ({Total} so far). Two fires of one automation can "
            + "reach admission out of order; raise Automations:TriggerRuns:MaxConcurrent if every slot is held "
            + "by a sleeping run.",
            item.TriggerId, item.AutomationId, _admissionOrderWait.TotalSeconds, total);
    }

    private void Discard(WorkItem item)
    {
        ReleaseTicket(item);
        MarkDone();
        _metrics.RecordTriggerRunDropped(DomainMetrics.TriggerRunDropReason.ShuttingDown);
    }

    private void RecordDrop(WorkItem item, string reason)
    {
        _metrics.RecordTriggerRunDropped(reason);
        var total = Interlocked.Increment(ref _dropped);
        if (total % 100 != 1)
        {
            return;
        }

        switch (reason)
        {
            case DomainMetrics.TriggerRunDropReason.ShuttingDown:
                _logger.LogWarning(
                    "Trigger {TriggerId} of automation {AutomationId} fired after the trigger run queue stopped; its "
                    + "run was dropped ({Total} dropped so far). A trigger host outlived the dispatcher during shutdown.",
                    item.TriggerId, item.AutomationId, total);
                break;
            case DomainMetrics.TriggerRunDropReason.NotificationQueueFull:
                _logger.LogWarning(
                    "The trigger notification queue is full ({Capacity}); dropped the fire of trigger {TriggerId} of "
                    + "automation {AutomationId}, its waiter notifications and its run ({Total} dropped so far). "
                    + "Waiter lookups are slower than the fires arriving; check the database.",
                    _queueCapacity, item.TriggerId, item.AutomationId, total);
                break;
            default:
                _logger.LogWarning(
                    "The trigger run queue is full ({Capacity}); dropped the run of trigger {TriggerId} of automation "
                    + "{AutomationId} ({Total} dropped so far). Runs are slower than the fires starting them; raise "
                    + "Automations:TriggerRuns:MaxConcurrent if sleeping automations hold every slot.",
                    _queueCapacity, item.TriggerId, item.AutomationId, total);
                break;
        }
    }

    private void MarkPending()
    {
        lock (_idleLock)
        {
            if (_pending++ == 0)
            {
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private void MarkDone()
    {
        lock (_idleLock)
        {
            _finished++;
            if (--_pending == 0)
            {
                _idle.TrySetResult();
            }
        }
    }

    private static TaskCompletionSource CompletedIdle()
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        idle.SetResult();
        return idle;
    }

    private readonly record struct WorkItem(
        Guid AutomationId,
        Guid TriggerId,
        Func<CancellationToken, Task<bool>>? Claim,
        Func<CancellationToken, Task>? Notify,
        QueuedRun? Run,
        ActivityContext? Parent,
        AdmissionTicket? Ticket);

    public delegate Task QueuedRun(Action admissionDecided, CancellationToken cancellationToken);

    private enum AdmissionGate
    {
        Proceed,
        Unordered,
        Requeue,
        Stopping,
    }

    private sealed class AdmissionTicket
    {
        private readonly TaskCompletionSource _own = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public AdmissionTicket(Task predecessor)
        {
            Predecessor = predecessor;
            Released = predecessor.IsCompleted ? _own.Task : Task.WhenAll(predecessor, _own.Task);
        }

        public Task Predecessor { get; }

        public Task Released { get; }

        public long? WaitingSince { get; set; }

        public void Release() => _own.TrySetResult();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Shutdown discarded {Count} queued trigger fire(s) whose run had not started.")]
    private static partial void LogShutdownDiscardedFires(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Trigger {TriggerId} of automation {AutomationId}: clustered fire claim was lost.")]
    private static partial void LogFireClaimLost(ILogger logger, Guid triggerId, Guid automationId);
}
