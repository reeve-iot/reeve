#pragma warning disable RWMACHINE001

using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunGrain
{
    [SingleNodeState("Lives in the run's one activation. A lost activation fails the calls that wait, and the caller reads the run's row.")]
    private readonly GrainWaiters<Guid, WorkflowRunSettling> waiters = new();

    public async Task<WorkflowRunSettling> Settled(CancellationToken cancellationToken)
    {
        if (run is null)
        {
            DeactivateOnIdle();
            return await ReadSettlingAsync()
                ?? (stop.Stopping ? throw new WorkflowWaitSiloStoppingException() : WorkflowRunSettling.Moved);
        }

        using var stopping = stop.Began.Register(() => _ = OnGrainAsync(() =>
        {
            AnswerIfStopping();
            return Task.CompletedTask;
        }));
        return await waiters.WaitAsync(
            ExecutionId,
            async () =>
            {
                await AnswerFromRowAsync();
                AnswerIfStopping();
            },
            cancellationToken);
    }

    private async Task<WorkflowRunSettling?> ReadSettlingAsync() =>
        WorkflowRunSettlings.Of(ExecutionId, (await store.FindAsync(ExecutionId))?.Row);

    private async Task AnswerFromRowAsync()
    {
        if (await ReadSettlingAsync() is { } settling)
        {
            waiters.Answer(ExecutionId, settling);
        }
    }

    private async Task AnswerOnIdleAsync()
    {
        if (!waiters.IsEmpty)
        {
            try
            {
                await AnswerFromRowAsync();
            }
            catch (Exception fault)
            {
                waiters.Fail(ExecutionId, fault);
            }
        }

        AnswerIfStopping();
    }

    private void AnswerClosed(Closure reason) => waiters.Answer(ExecutionId, reason switch
    {
        Closure.Final => WorkflowRunSettling.Finished,
        Closure.Resend => WorkflowRunSettling.Moved,
        _ => throw new InvalidOperationException($"The run grain was closed in a way it does not know: {reason}."),
    });

    private void AnswerIfStopping()
    {
        if (stop.Stopping && !ticking && (!scheduled || delayed))
        {
            FailForStop();
        }
    }

    private void FailForStop() => waiters.Fail(ExecutionId, new WorkflowWaitSiloStoppingException());
}
