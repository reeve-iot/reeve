using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunGrain
{
    [SingleNodeState("Lives in the run's one activation. A lost activation fails the calls that wait, and the caller reads the run's row.")]
    private readonly GrainWaiters<Guid, WorkflowRunSettling> waiters = new();

    [SingleNodeState("Lives in the run's one activation. It is what the closed kernel stored last, kept for the caller that asks how the run ended; without it the caller reads the run's row.")]
    private StoredRun? last;

    private bool awaited;

    public async Task<WorkflowRunSettling> Settled(CancellationToken cancellationToken)
    {
        awaited |= WorkflowRunAwaitedMark.Take() is not null;
        if (Known() is { } known)
        {
            if (run is null)
            {
                Leave();
            }

            return known;
        }

        if (run is null && closure != Closure.Unopened)
        {
            DeactivateOnIdle();
            return stop.Stopping ? throw new WorkflowWaitSiloStoppingException() : WorkflowRunSettling.Moved;
        }

        using var stopping = stop.Began.Register(() => _ = OnGrainAsync(() =>
        {
            AnswerIfStopping();
            return Task.CompletedTask;
        }));
        return await waiters.WaitAsync(
            ExecutionId,
            () =>
            {
                AnswerIfStopping();
                return Task.CompletedTask;
            },
            cancellationToken);
    }

    public Task<WorkflowRunEnding?> Ended()
    {
        awaited = false;
        var stored = run is { } open ? open.Latest : last;
        if (run is null && closure != Closure.Unopened)
        {
            DeactivateOnIdle();
        }

        return Task.FromResult(WorkflowRunEnding.Of(stored));
    }

    private WorkflowRunSettling? Known()
    {
        if (run is { } open)
        {
            return open.Latest is { } stored ? WorkflowRunSettlings.Of(ExecutionId, stored.Row) : null;
        }

        return closure switch
        {
            Closure.Unopened => null,
            Closure.Final => WorkflowRunSettlings.Of(ExecutionId, last?.Row),
            Closure.Resend => last is { Row.State: MachineRunState.Finished } ? WorkflowRunSettling.Finished : null,
            _ => throw UnknownClosure(closure),
        };
    }

    private void AnswerKnown()
    {
        try
        {
            if (Known() is { } settling)
            {
                waiters.Answer(ExecutionId, settling);
            }
        }
        catch (InvalidOperationException fault)
        {
            waiters.Fail(ExecutionId, fault);
        }
    }

    private void AnswerOnIdle()
    {
        AnswerKnown();
        AnswerIfStopping();
    }

    private void AnswerClosed()
    {
        AnswerKnown();
        waiters.Answer(ExecutionId, WorkflowRunSettling.Moved);
    }

    private void Leave()
    {
        if (awaited && closure == Closure.Final)
        {
            stepTimer.Change(options.Value.EndedHold, Timeout.InfiniteTimeSpan);
            return;
        }

        DeactivateOnIdle();
    }

    private Task TimeIsUpAsync()
    {
        switch (closure)
        {
            case Closure.Unopened:
                return OpenLateAsync(granted: null, marked: false);
            case Closure.Final:
                DeactivateOnIdle();
                return Task.CompletedTask;
            case Closure.Resend:
                return Task.CompletedTask;
            default:
                throw UnknownClosure(closure);
        }
    }

    private static InvalidOperationException UnknownClosure(Closure closure) =>
        new($"The run grain was closed in a way it does not know: {closure}.");

    private void AnswerIfStopping()
    {
        if (!stop.Stopping)
        {
            return;
        }

        if (run is null)
        {
            LeaveUnopened();
        }
        else if (!ticking && (!scheduled || delayed))
        {
            FailForStop();
        }
    }

    private void LeaveUnopened()
    {
        if (closure == Closure.Unopened && !opening)
        {
            DeactivateOnIdle();
            waiters.Answer(ExecutionId, WorkflowRunSettling.Moved);
        }
    }

    private void FailForStop() => waiters.Fail(ExecutionId, new WorkflowWaitSiloStoppingException());
}
