using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Runtime.Placement;
using Orleans.Runtime;
using Orleans.Serialization;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunGrain(
    IWorkflowRunKernels kernels,
    WorkflowRunStop stop,
    ISiloStatusOracle silos,
    IMachineRunStore store,
    WorkflowRunCalls calls,
    DevicePropertyWaits propertyWaits,
    IOptions<WorkflowRunGrainOptions> options,
    Serializer<WorkflowRunGrant> grants,
    ILogger<WorkflowRunGrain> logger) : Grain, IWorkflowRunGrain, IRemindable, IWorkflowRunAlarms
{
    [SingleNodeState("Lives in the run's one activation. It only stops a delivery from being handed back for ever between activations that lose the run; without it the delivery gets another try.")]
    private readonly HashSet<MachineRunDelivery> receivedAfterLost = new(ReferenceEqualityComparer.Instance);

    [SingleNodeState("Lives in the run's one activation. It holds signals the closed kernel refused until the step that closed it is applied; a lost silo loses them like any queued signal.")]
    private readonly WorkflowRunMissedSignals missed = new();

    private readonly TimeSpan retryInterval = options.Value.RetryInterval;
    private TaskScheduler scheduler = null!;
    private IGrainTimer stepTimer = null!;
    private IGrainTimer wakeTimer = null!;
    private IWorkflowRunKernel? run;
    private Closure closure;
    private bool scheduled;
    private bool delayed;
    private bool ticking;
    private bool firstStepDelayed;
    private bool wakeBeforeStep;

    private enum Closure
    {
        Final,
        Resend,
    }

    private Guid ExecutionId => this.GetPrimaryKey();

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var marked = WorkflowDebugMark.Read();
        WorkflowDebugMark.Remove();
        var granted = WorkflowRunGrantMark.Take(grants);
        scheduler = TaskScheduler.Current;
        stepTimer = CreateTimer(StepAsync);
        wakeTimer = CreateTimer(WakeTimerAsync);
        var opened = kernels.Open(ExecutionId, new WorkflowRunSchedule(this, kernels.Clock, retryInterval, options.Value.ReminderPeriod), retryInterval);
        MachineRunActivation activation;
        try
        {
            activation = await opened.ActivateAsync(granted, cancellationToken);
        }
        catch
        {
            await opened.DisposeAsync();
            throw;
        }

        run = opened;
        LogFailures(activation.Failures);
        ReportRelease(activation.ReleasedRevision, opened);
        var refused = marked && activation is MachineRunActivation.Step or MachineRunActivation.Idle && !await AttachAsync(opened);
        switch (activation)
        {
            case MachineRunActivation.Step:
                StepUnlessIneligible();
                break;
            case MachineRunActivation.Idle:
                break;
            case MachineRunActivation.Missing or MachineRunActivation.Ended or MachineRunActivation.NotGranted:
                await CloseAsync(Closure.Final);
                break;
            case MachineRunActivation.Lost:
                await CloseAsync(Closure.Resend);
                break;
            default:
                throw new InvalidOperationException($"The kernel answered an activation the run grain does not know: {activation.GetType().Name}.");
        }

        if (refused)
        {
            CancelOpen(opened);
        }
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        if (run is not { } open)
        {
            return;
        }

        debugger?.Close();
        var wasStepping = scheduled || ticking;
        run = null;
        closure = Closure.Resend;
        try
        {
            var drained = await open.StepAsync(new CancellationToken(canceled: true));
            LogFailures(drained.Failures);
            if (drained is MachineRunStep.Stopped stopped
                && (wasStepping || stopped.Undelivered.Count > 0 || stopped.CancelPending))
            {
                HandOver(stopped.Undelivered, stopped.CancelPending, afterLost: false);
            }
        }
        catch (Exception exception)
        {
            LogDrainFailed(logger, exception, ExecutionId);
        }
        finally
        {
            await open.DisposeAsync();
        }
    }

    public Task Run()
    {
        var marked = WorkflowDebugMark.Read();
        WorkflowDebugMark.Remove();
        WorkflowRunGrantMark.Remove();
        if (run is not { } open)
        {
            Refuse(grain => grain.Run());
            return Task.CompletedTask;
        }

        return marked && !attachAsked ? AttachOrCancelAsync(open) : Task.CompletedTask;
    }

    public Task Cancel()
    {
        if (run is not { } open)
        {
            Refuse(grain => grain.Cancel());
            return Task.CompletedTask;
        }

        CancelOpen(open);
        return Task.CompletedTask;
    }

    public Task Deliver(WorkflowRunDelivery delivery)
    {
        if (run is not { } open)
        {
            DetachIfFinished(delivery);
            Refuse(grain => grain.Deliver(delivery));
            return Task.CompletedTask;
        }

        Follow(Receive(open, WorkflowRunDeliveries.ToKernel(delivery)), StepNow);
        return Task.CompletedTask;
    }

    public Task HandBack(WorkflowRunHandBack handBack)
    {
        if (run is not { } open)
        {
            foreach (var carried in handBack.Undelivered)
            {
                DetachIfFinished(carried);
            }

            Refuse(grain => grain.HandBack(handBack));
            return Task.CompletedTask;
        }

        foreach (var carried in handBack.Undelivered)
        {
            var delivery = WorkflowRunDeliveries.ToKernel(carried);
            if (handBack.AfterLost)
            {
                receivedAfterLost.Add(delivery);
            }

            Follow(Receive(open, delivery), StepUnlessIneligible);
        }

        if (handBack.CancelPending)
        {
            CancelOpen(open);
        }

        return Task.CompletedTask;
    }

    public Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (run is not { } open)
        {
            Refuse(grain => grain.Run());
            return Task.CompletedTask;
        }

        Follow(open.Wake(), StepNow);
        return Task.CompletedTask;
    }

    Task IWorkflowRunAlarms.RegisterReminderAsync(string name, TimeSpan due, TimeSpan period) =>
        OnGrainAsync(() => this.RegisterOrUpdateReminder(name, due, period));

    Task IWorkflowRunAlarms.UnregisterReminderAsync(string name) =>
        OnGrainAsync(async () =>
        {
            if (await this.GetReminder(name) is { } reminder)
            {
                await this.UnregisterReminder(reminder);
            }
        });

    void IWorkflowRunAlarms.SetTimer(TimeSpan due, TimeSpan period) => wakeTimer.Change(due, period);

    void IWorkflowRunAlarms.ClearTimer() => wakeTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private Task OnGrainAsync(Func<Task> work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.None, scheduler).Unwrap();

    private IGrainTimer CreateTimer(Func<CancellationToken, Task> callback) =>
        this.RegisterGrainTimer(callback, new GrainTimerCreationOptions
        {
            DueTime = Timeout.InfiniteTimeSpan,
            Period = Timeout.InfiniteTimeSpan,
            Interleave = true,
            KeepAlive = true,
        });

    private Task WakeTimerAsync(CancellationToken cancellationToken)
    {
        if (run is { } open)
        {
            Follow(open.Wake(), StepNow);
        }

        return Task.CompletedTask;
    }

    private void StepUnlessIneligible()
    {
        if (kernels.HostEligible)
        {
            StepNow();
            return;
        }

        StepAfter(retryInterval);
        firstStepDelayed = true;
    }

    private void StepNow() => StepAfter(TimeSpan.Zero);

    private void StepAfter(TimeSpan due)
    {
        scheduled = true;
        delayed = due > TimeSpan.Zero;
        firstStepDelayed = false;
        stepTimer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private MachineRunSignal Receive(IWorkflowRunKernel open, MachineRunDelivery delivery)
    {
        var signal = open.Deliver(delivery);
        if (ticking && signal is MachineRunSignal.Dropped)
        {
            missed.Delivery(delivery);
        }

        return signal;
    }

    private static void Follow(MachineRunSignal signal, Action step)
    {
        switch (signal)
        {
            case MachineRunSignal.Dropped or MachineRunSignal.Noted:
                break;
            case MachineRunSignal.StartStepping:
                step();
                break;
            default:
                throw new InvalidOperationException($"The kernel answered a signal the run grain does not know: {signal}.");
        }
    }

    private void CancelOpen(IWorkflowRunKernel open)
    {
        var signal = open.Cancel();
        if (signal is MachineRunSignal.Dropped)
        {
            missed.Cancel();
        }

        Follow(signal, StepNow);
        if (firstStepDelayed)
        {
            StepNow();
        }
    }

    private async Task StepAsync(CancellationToken cancellationToken)
    {
        scheduled = false;
        if (run is not { } open)
        {
            return;
        }

        firstStepDelayed = false;
        missed.Clear();
        if (wakeBeforeStep)
        {
            wakeBeforeStep = false;
            open.Wake();
        }

        MachineRunStep result;
        ticking = true;
        var hostStop = stop.StepStarted();
        try
        {
            result = await Task.Run(() => open.StepAsync(hostStop), CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogStepFailed(logger, exception, ExecutionId);
            wakeBeforeStep = true;
            if (!scheduled)
            {
                StepAfter(retryInterval);
            }

            ticking = false;
            AnswerIfStopping();
            return;
        }
        finally
        {
            stop.StepEnded();
            ticking = false;
        }

        LogFailures(result.Failures);
        ReportRelease(result.ReleasedRevision, open);
        debugger?.Announced(result.Announce);
        await ApplyAsync(result);
    }

    private async Task ApplyAsync(MachineRunStep result)
    {
        switch (result)
        {
            case MachineRunStep.Continue:
                missed.Clear();
                StepNow();
                break;
            case MachineRunStep.Idle idle:
                missed.Clear();
                DelayDeactivation(idle.KeepAlive || Debugged ? TimeSpan.MaxValue : TimeSpan.Zero);
                await AnswerOnIdleAsync();
                break;
            case MachineRunStep.Held:
                missed.Clear();
                DelayDeactivation(TimeSpan.MaxValue);
                AnswerIfStopping();
                break;
            case MachineRunStep.Ended:
                var ended = CloseAsync(Closure.Final);
                DeactivateOnIdle();
                await ended;
                break;
            case MachineRunStep.Lost lost:
                var losing = CloseAsync(Closure.Resend);
                DeactivateOnIdle();
                if (lost.Current is { State: not MachineRunState.Finished })
                {
                    HandOver(lost.Undelivered, lost.CancelPending, afterLost: true);
                }

                await losing;
                break;
            case MachineRunStep.Migrate migrate:
                var moving = CloseAsync(Closure.Resend);
                Move();
                HandOver(migrate.Undelivered, cancelPending: false, afterLost: false);
                await moving;
                break;
            case MachineRunStep.Stopped stopped:
                if (stop.Stopping)
                {
                    FailForStop();
                }

                var stopping = CloseAsync(Closure.Resend);
                if (stop.Stopping || stopped.CancelPending)
                {
                    DeactivateOnIdle();
                }
                else
                {
                    Move();
                }

                HandOver(stopped.Undelivered, stopped.CancelPending, afterLost: false);
                await stopping;
                break;
            default:
                throw new InvalidOperationException($"The kernel answered a step the run grain does not know: {result.GetType().Name}.");
        }
    }

    private ValueTask CloseAsync(Closure reason)
    {
        var closing = run!;
        run = null;
        closure = reason;
        scheduled = false;
        debugger?.Close();
        AnswerClosed(reason);
        return closing.DisposeAsync();
    }

    private void Move()
    {
        var others = OtherSilos();
        if (others.Length == 0)
        {
            DeactivateOnIdle();
            return;
        }

        RequestContext.Set(IPlacementDirector.PlacementHintKey, others[Random.Shared.Next(others.Length)]);
        try
        {
            MigrateOnIdle();
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    private SiloAddress[] OtherSilos() =>
        [.. silos.GetApproximateSiloStatuses(onlyActive: true).Keys.Where(silo => !silo.Equals(silos.SiloAddress))];

    private void HandOver(IReadOnlyList<MachineRunDelivery> undelivered, bool cancelPending, bool afterLost)
    {
        var carried = missed.Merge(undelivered, cancelPending);
        var plan = WorkflowRunHandBackPlan.For(carried.Undelivered, carried.CancelPending, afterLost, receivedAfterLost);
        foreach (var dropped in plan.Dropped)
        {
            LogDeliveryDropped(logger, ExecutionId, dropped.Key, dropped.WaitSequence);
        }

        if (stop.Stopping && OtherSilos().Length == 0)
        {
            ReportLost(plan.HandBack);
            return;
        }

        Send(plan.HandBack is { } handBack ? grain => grain.HandBack(handBack) : grain => grain.Run());
    }

    private void ReportLost(WorkflowRunHandBack? handBack)
    {
        if (handBack is not null)
        {
            LogHandBackLost(logger, ExecutionId, handBack.CancelPending, handBack.Undelivered.Length);
        }
    }

    private void DetachIfFinished(WorkflowRunDelivery delivery)
    {
        if (closure == Closure.Final)
        {
            propertyWaits.Detach(ExecutionId, delivery.Key, delivery.WaitSequence);
        }
    }

    private void Refuse(Func<IWorkflowRunGrain, Task> call)
    {
        DeactivateOnIdle();
        switch (closure)
        {
            case Closure.Final:
                break;
            case Closure.Resend:
                Send(call);
                break;
            default:
                throw new InvalidOperationException($"The run grain was closed in a way it does not know: {closure}.");
        }
    }

    private void Send(Func<IWorkflowRunGrain, Task> call) =>
        calls.Send(GrainFactory.GetGrain<IWorkflowRunGrain>(ExecutionId), ExecutionId, call);

    private void ReportRelease(long? releasedRevision, IWorkflowRunKernel open)
    {
        if (releasedRevision is { } revision && open.WorkflowId is { } workflowId)
        {
            GrainFactory.GetGrain<IWorkflowGrain>(workflowId).Released(ExecutionId, revision).Ignore();
        }
    }

    private void LogFailures(IReadOnlyList<Exception> failures)
    {
        foreach (var failure in failures)
        {
            LogSeamFailed(logger, failure, ExecutionId);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A step of the workflow run {ExecutionId} failed; it is retried.")]
    private static partial void LogStepFailed(ILogger logger, Exception exception, Guid executionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A duty after a commit of the workflow run {ExecutionId} failed; the run goes on.")]
    private static partial void LogSeamFailed(ILogger logger, Exception exception, Guid executionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The queued deliveries of the workflow run {ExecutionId} could not be collected while its activation ended.")]
    private static partial void LogDrainFailed(ILogger logger, Exception exception, Guid executionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The delivery {Key} at wait {WaitSequence} of the workflow run {ExecutionId} is dropped: two activations in a row lost the run to another writer.")]
    private static partial void LogDeliveryDropped(ILogger logger, Guid executionId, string key, long waitSequence);

    [LoggerMessage(Level = LogLevel.Warning, Message = "This silo is stopping and no other is active, so what was queued for the workflow run {ExecutionId} is lost (cancel lost: {CancelLost}, deliveries lost: {Deliveries}). The run goes on when a silo is back; a lost cancel has to be sent again.")]
    private static partial void LogHandBackLost(ILogger logger, Guid executionId, bool cancelLost, int deliveries);
}
