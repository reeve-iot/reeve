using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowGrain(
    IMachineRunStore store,
    WorkflowRunStop stop,
    WorkflowAdmissionRecorder recorder,
    WorkflowRunCalls calls,
    IApplicationClock clock,
    IOptions<WorkflowGrainOptions> options,
    ILogger<WorkflowGrain> logger) : Grain, IWorkflowGrain, IRemindable
{
    private const string Backstop = "backstop";

    private static readonly TimeSpan DebugMarkLifetime = TimeSpan.FromHours(24);

    [SingleNodeState("Lives in the workflow's one activation. It only tells a caller that waits why its run was refused; without it the answer is Missing.")]
    private readonly RememberedRefusals refusals = new(clock.Time);

    [SingleNodeState("Lives in the workflow's one activation. It only marks the run of a debug session when it is told to run; a lost activation sends it unmarked and it runs without its debugger.")]
    private readonly ExpiringEntries<Guid, bool> debugged = new(clock.Time);

    private bool armed;

    public async Task<WorkflowStartAnswer> Start(WorkflowRunStart start)
    {
        var workflowId = this.GetPrimaryKey();
        if (start.Debugged)
        {
            debugged.Set(start.ExecutionId, true, DebugMarkLifetime);
        }

        MachineWorkflowActions actions;
        try
        {
            await ArmAsync();
            actions = await Kernel().StartAsync(start.AdmissionTo(workflowId), CancellationToken.None);
        }
        catch (MachineRunStoreException fault) when (fault.Code == MachineRunStoreRules.StartUnconfirmed)
        {
            FailPlaced(fault);
            throw;
        }
        catch (Exception fault)
        {
            debugged.Remove(start.ExecutionId);
            LogNotStored(logger, fault, workflowId, start.ExecutionId);
            return new WorkflowStartAnswer.NotStored();
        }

        await CarryOutAsync(actions);
        return AnswerOf(start.ExecutionId, actions);
    }

    public Task PlaceReleased() => ReconcileCoreAsync();

    public Task DebuggerAttached(Guid executionId)
    {
        debugged.Remove(executionId);
        return Task.CompletedTask;
    }

    public Task Reconcile() => ReconcileCoreAsync();

    public async Task<WorkflowCancelAnswer> Cancel(Guid executionId)
    {
        MachineWorkflowCancel cancellation;
        try
        {
            cancellation = await Kernel().CancelAsync(executionId, CancellationToken.None);
        }
        catch (Exception fault)
        {
            placements.Fail(executionId, fault);
            throw;
        }

        switch (cancellation)
        {
            case MachineWorkflowCancel.Cancelled:
                placements.Answer(executionId, new WorkflowStartAnswer.Cancelled());
                return WorkflowCancelAnswer.Cancelled;
            case MachineWorkflowCancel.ForwardToRun:
                _ = SendCancelUntilTakenAsync(executionId);
                return WorkflowCancelAnswer.ForwardedToRun;
            case MachineWorkflowCancel.Finished:
                return WorkflowCancelAnswer.AlreadyFinished;
            case MachineWorkflowCancel.Missing:
                return WorkflowCancelAnswer.Missing;
            default:
                throw new InvalidOperationException($"Unknown workflow cancel result {cancellation}.");
        }
    }

    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        armed = true;
        var actions = await ReconcileCoreAsync();
        if (!actions.Backstop)
        {
            await DisarmAsync();
        }
    }

    private MachineWorkflowKernel Kernel() =>
        new(this.GetPrimaryKey(), new MachineWorkflowKernelServices(store, clock.Time));

    private async Task<MachineWorkflowActions> ReconcileCoreAsync()
    {
        try
        {
            return await ReconcileRunsAsync();
        }
        catch (Exception fault)
        {
            FailPlaced(fault);
            throw;
        }
    }

    private async Task<MachineWorkflowActions> ReconcileRunsAsync()
    {
        await ArmAsync();
        var actions = await Kernel().ReconcileAsync(CancellationToken.None);
        await CarryOutAsync(actions);
        return actions;
    }

    private async Task CarryOutAsync(MachineWorkflowActions actions)
    {
        var workflowId = this.GetPrimaryKey();
        Remember(actions.Audit);
        AnswerPlaced(actions);
        foreach (var failure in actions.Failures)
        {
            LogNotDecided(logger, failure, workflowId);
        }

        if (actions.Failures is [var first, ..])
        {
            FailPlaced(first);
        }

        await recorder.RecordAsync(workflowId, actions);
        foreach (var executionId in actions.Cancel)
        {
            _ = SendCancelAsync(executionId);
        }

        foreach (var row in actions.Run)
        {
            _ = SendRunAsync(row.ExecutionId);
        }
    }

    private WorkflowStartAnswer AnswerOf(Guid executionId, MachineWorkflowActions actions)
    {
        if (refusals.Find(executionId) is { } refusal)
        {
            return refusal;
        }

        if (actions.Run.Any(row => row.ExecutionId == executionId))
        {
            return new WorkflowStartAnswer.Started();
        }

        return actions.Audit.Any(audit => audit is MachineWorkflowAudit.RestartPending pending && pending.Row.ExecutionId == executionId)
            ? new WorkflowStartAnswer.RestartPending()
            : new WorkflowStartAnswer.Queued();
    }

    private void Remember(IReadOnlyList<MachineWorkflowAudit> audits)
    {
        foreach (var audit in audits)
        {
            switch (audit)
            {
                case MachineWorkflowAudit.Refused refused:
                    refusals.Remember(
                        refused.Row.ExecutionId,
                        new WorkflowStartAnswer.Refused(WorkflowRefusals.OutcomeOf(refused.Refusal), refused.Reason));
                    break;
                case MachineWorkflowAudit.StoodAside aside:
                    refusals.Remember(
                        aside.Row.ExecutionId,
                        new WorkflowStartAnswer.Refused(WorkflowAdmissionOutcomes.Skipped, aside.Reason));
                    break;
                case MachineWorkflowAudit.Queued or MachineWorkflowAudit.RestartPending or MachineWorkflowAudit.Granted:
                    break;
                default:
                    throw new InvalidOperationException($"Unknown workflow audit {audit}.");
            }
        }
    }

    private async Task<WorkflowStartAnswer> AnswerFromRowAsync(Guid executionId)
    {
        if (await store.FindAsync(executionId) is not { } snapshot)
        {
            return new WorkflowStartAnswer.Missing();
        }

        return snapshot.Row.State switch
        {
            MachineRunState.Finished when snapshot.Row.GrantedAt is null => new WorkflowStartAnswer.Cancelled(),
            MachineRunState.Queued => new WorkflowStartAnswer.Queued(),
            MachineRunState.RestartPending => new WorkflowStartAnswer.RestartPending(),
            MachineRunState.Running or MachineRunState.Parked or MachineRunState.Finished => new WorkflowStartAnswer.Started(),
            var state => throw new InvalidOperationException($"Unknown run state {state}."),
        };
    }

    private async Task SendRunAsync(Guid executionId)
    {
        try
        {
            MarkDebugged(executionId);
            await GrainFactory.GetGrain<IWorkflowRunGrain>(executionId).Run();
        }
        catch (Exception exception)
        {
            LogRunNotSent(logger, exception, this.GetPrimaryKey(), executionId);
        }
    }

    private void MarkDebugged(Guid executionId)
    {
        if (debugged.TryGet(executionId, out _))
        {
            WorkflowDebugMark.Set();
            return;
        }

        WorkflowDebugMark.Remove();
    }

    private async Task SendCancelUntilTakenAsync(Guid executionId)
    {
        var run = GrainFactory.GetGrain<IWorkflowRunGrain>(executionId);
        try
        {
            await run.Cancel();
        }
        catch (Exception exception)
        {
            LogCancelNotSent(logger, exception, this.GetPrimaryKey(), executionId);
            calls.Send(run, executionId, waiting => waiting.Cancel());
        }
    }

    private async Task SendCancelAsync(Guid executionId)
    {
        try
        {
            await GrainFactory.GetGrain<IWorkflowRunGrain>(executionId).Cancel();
        }
        catch (Exception exception)
        {
            LogCancelNotSent(logger, exception, this.GetPrimaryKey(), executionId);
        }
    }

    private async Task ArmAsync()
    {
        if (armed)
        {
            return;
        }

        var period = options.Value.BackstopPeriod;
        await this.RegisterOrUpdateReminder(Backstop, period, period);
        armed = true;
    }

    private async Task DisarmAsync()
    {
        armed = false;
        if (await this.GetReminder(Backstop) is { } reminder)
        {
            await this.UnregisterReminder(reminder);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Workflow {WorkflowId}: run {ExecutionId} was not stored and does not start.")]
    private static partial void LogNotStored(ILogger logger, Exception exception, Guid workflowId, Guid executionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId}: a waiting run could not be decided or promoted; the next reconcile tries again.")]
    private static partial void LogNotDecided(ILogger logger, Exception exception, Guid workflowId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId}: run {ExecutionId} could not be told to run; the next reconcile tells it again.")]
    private static partial void LogRunNotSent(ILogger logger, Exception exception, Guid workflowId, Guid executionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId}: run {ExecutionId} could not be told to cancel.")]
    private static partial void LogCancelNotSent(ILogger logger, Exception exception, Guid workflowId, Guid executionId);
}
