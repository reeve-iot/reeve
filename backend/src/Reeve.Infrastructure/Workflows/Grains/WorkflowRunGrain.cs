#pragma warning disable RWMACHINE001
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Runtime.Placement;
using Orleans.Runtime;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunGrain(
    WorkflowRunKernels kernels,
    WorkflowRunStop stop,
    ISiloStatusOracle silos,
    IOptions<WorkflowRunGrainOptions> options,
    ILogger<WorkflowRunGrain> logger) : Grain, IWorkflowRunGrain, IRemindable, IWorkflowRunAlarms
{
    private readonly HashSet<MachineRunDelivery> receivedAfterLost = new(ReferenceEqualityComparer.Instance);
    private readonly TimeSpan retryInterval = options.Value.RetryInterval;
    private TaskScheduler scheduler = null!;
    private IGrainTimer stepTimer = null!;
    private IGrainTimer wakeTimer = null!;
    private WorkflowRunKernel? run;
    private Closure closure;
    private bool stepping;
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
        scheduler = TaskScheduler.Current;
        stepTimer = CreateTimer(StepAsync);
        wakeTimer = CreateTimer(WakeTimerAsync);
        var opened = kernels.Open(ExecutionId, new WorkflowRunSchedule(this, kernels.Clock, retryInterval), retryInterval);
        MachineRunActivation activation;
        try
        {
            activation = await opened.Kernel.ActivateAsync(cancellationToken);
        }
        catch
        {
            await opened.DisposeAsync();
            throw;
        }

        run = opened;
        LogFailures(activation.Failures);
        ReportPromotion(activation.PromoteWorkflow, opened);
        switch (activation)
        {
            case MachineRunActivation.Step:
                StartFirstStep();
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
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        if (run is not { } open)
        {
            return;
        }

        var wasStepping = stepping;
        run = null;
        closure = Closure.Resend;
        try
        {
            var drained = await open.Kernel.StepAsync(new CancellationToken(canceled: true));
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
        if (run is null)
        {
            Refuse(grain => grain.Run());
        }

        return Task.CompletedTask;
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
            Refuse(grain => grain.Deliver(delivery));
            return Task.CompletedTask;
        }

        Follow(open.Kernel.Deliver(WorkflowRunDeliveries.ToKernel(delivery)));
        return Task.CompletedTask;
    }

    public Task HandBack(WorkflowRunHandBack handBack)
    {
        if (run is not { } open)
        {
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

            Follow(open.Kernel.Deliver(delivery));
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

        Follow(open.Kernel.Wake());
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
            Follow(open.Kernel.Wake());
        }

        return Task.CompletedTask;
    }

    private void StartFirstStep()
    {
        if (kernels.Eligibility.HostEligible)
        {
            StepAfter(TimeSpan.Zero);
            return;
        }

        StepAfter(retryInterval);
        firstStepDelayed = true;
    }

    private void StepAfter(TimeSpan due)
    {
        stepping = true;
        firstStepDelayed = false;
        stepTimer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void Follow(MachineRunSignal signal)
    {
        switch (signal)
        {
            case MachineRunSignal.Dropped or MachineRunSignal.Noted:
                break;
            case MachineRunSignal.StartStepping:
                StepAfter(TimeSpan.Zero);
                break;
            default:
                throw new InvalidOperationException($"The kernel answered a signal the run grain does not know: {signal}.");
        }
    }

    private void CancelOpen(WorkflowRunKernel open)
    {
        Follow(open.Kernel.Cancel());
        if (firstStepDelayed)
        {
            StepAfter(TimeSpan.Zero);
        }
    }

    private async Task StepAsync(CancellationToken cancellationToken)
    {
        if (run is not { } open)
        {
            return;
        }

        firstStepDelayed = false;
        if (wakeBeforeStep)
        {
            wakeBeforeStep = false;
            open.Kernel.Wake();
        }

        MachineRunStep result;
        try
        {
            result = await Task.Run(() => open.Kernel.StepAsync(stop.Token), CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogStepFailed(logger, exception, ExecutionId);
            wakeBeforeStep = true;
            StepAfter(retryInterval);
            return;
        }

        LogFailures(result.Failures);
        ReportPromotion(result.PromoteWorkflow, open);
        await ApplyAsync(result);
    }

    private async Task ApplyAsync(MachineRunStep result)
    {
        switch (result)
        {
            case MachineRunStep.Continue:
                StepAfter(TimeSpan.Zero);
                break;
            case MachineRunStep.Idle idle:
                stepping = false;
                DelayDeactivation(idle.KeepAlive ? TimeSpan.MaxValue : TimeSpan.Zero);
                break;
            case MachineRunStep.Held:
                stepping = false;
                DelayDeactivation(TimeSpan.MaxValue);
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
                var stopping = CloseAsync(Closure.Resend);
                DeactivateOnIdle();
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
        stepping = false;
        return closing.DisposeAsync();
    }

    private void Move()
    {
        var others = silos.GetApproximateSiloStatuses(onlyActive: true).Keys.Where(silo => !silo.Equals(silos.SiloAddress)).ToArray();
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

    private void HandOver(IReadOnlyList<MachineRunDelivery> undelivered, bool cancelPending, bool afterLost)
    {
        var plan = WorkflowRunHandBackPlan.For(undelivered, cancelPending, afterLost, receivedAfterLost);
        foreach (var dropped in plan.Dropped)
        {
            LogDeliveryDropped(logger, ExecutionId, dropped.Key, dropped.WaitSequence);
        }

        Send(plan.HandBack is { } handBack ? grain => grain.HandBack(handBack) : grain => grain.Run());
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

    private void Send(Func<IWorkflowRunGrain, Task> call)
    {
        var executionId = ExecutionId;
        _ = call(GrainFactory.GetGrain<IWorkflowRunGrain>(executionId)).ContinueWith(
            failed => LogSendFailed(logger, failed.Exception!, executionId),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private void ReportPromotion(bool promote, WorkflowRunKernel open)
    {
        if (promote && open.Observer.WorkflowId is { } workflowId)
        {
            GrainFactory.GetGrain<IWorkflowGrain>(workflowId).PlaceReleased().Ignore();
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "A call of the workflow run {ExecutionId} to its next activation failed; its reminders bring it back.")]
    private static partial void LogSendFailed(ILogger logger, Exception exception, Guid executionId);
}
