using Microsoft.Extensions.Logging;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunGrain
{
    [SingleNodeState("Lives in the run's one activation until it is opened. It holds the calls that reached the run ahead of its Run; an activation that ends unopened sends them to the next one.")]
    private readonly List<Func<IWorkflowRunGrain, Task>> early = [];

    private bool opening;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var marked = WorkflowDebugMark.Read();
        WorkflowDebugMark.Remove();
        var granted = WorkflowRunGrantMark.Take(grants);
        var runOnItsWay = WorkflowRunAwaitedMark.Take();
        awaited = runOnItsWay is not null;
        scheduler = TaskScheduler.Current;
        stepTimer = CreateTimer(StepAsync);
        wakeTimer = CreateTimer(WakeTimerAsync);
        if (granted is null && runOnItsWay is true)
        {
            stepTimer.Change(options.Value.RunPatience, Timeout.InfiniteTimeSpan);
            return;
        }

        await OpenAsync(granted, marked, cancellationToken);
    }

    private async Task OpenLateAsync(MachineRunSnapshot? granted, bool marked)
    {
        if (opening)
        {
            return;
        }

        opening = true;
        stepTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            await OpenAsync(granted, marked, CancellationToken.None);
        }
        catch (Exception fault)
        {
            LogNotOpened(logger, fault, ExecutionId);
            closure = Closure.Resend;
            waiters.Fail(ExecutionId, fault);
        }

        if (run is null)
        {
            Leave();
        }

        AnswerIfStopping();
        await TakeEarlyAsync();
    }

    private async Task OpenAsync(MachineRunSnapshot? granted, bool marked, CancellationToken cancellationToken)
    {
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
                AnswerKnown();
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

    private Task GiveUpUnopenedAsync()
    {
        closure = Closure.Resend;
        waiters.Answer(ExecutionId, WorkflowRunSettling.Moved);
        return TakeEarlyAsync();
    }

    private async Task TakeEarlyAsync()
    {
        var calls = early.ToArray();
        early.Clear();
        foreach (var call in calls)
        {
            await call(this);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The workflow run {ExecutionId} could not be opened. Whoever waits for its outcome is told, and the backstop of its workflow runs it again.")]
    private static partial void LogNotOpened(ILogger logger, Exception exception, Guid executionId);
}
