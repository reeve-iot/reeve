#pragma warning disable RWMACHINE001

using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowGrain
{
    [SingleNodeState("Lives in the workflow's one activation. A lost activation fails the calls that wait, and the caller reads the run's row.")]
    private readonly GrainWaiters<Guid, WorkflowStartAnswer> placements = new();

    public async Task<WorkflowStartAnswer> Placed(Guid executionId, CancellationToken cancellationToken)
    {
        var scheduler = TaskScheduler.Current;
        using var stopping = stop.Began.Register(() => _ = Task.Factory.StartNew(
            AnswerIfStopping, CancellationToken.None, TaskCreationOptions.None, scheduler));
        return await placements.WaitAsync(
            executionId,
            async () =>
            {
                var answer = refusals.Find(executionId) ?? await AnswerFromRowAsync(executionId);
                if (answer is not (WorkflowStartAnswer.Queued or WorkflowStartAnswer.RestartPending))
                {
                    placements.Answer(executionId, answer);
                }

                AnswerIfStopping();
            },
            cancellationToken);
    }

    private void AnswerPlaced(MachineWorkflowActions actions)
    {
        foreach (var row in actions.Run)
        {
            placements.Answer(row.ExecutionId, new WorkflowStartAnswer.Started());
        }

        foreach (var executionId in placements.Keys)
        {
            if (refusals.Find(executionId) is { } refusal)
            {
                placements.Answer(executionId, refusal);
            }
        }
    }

    private void AnswerIfStopping()
    {
        if (!stop.Stopping || placements.IsEmpty)
        {
            return;
        }

        foreach (var executionId in placements.Keys)
        {
            placements.Answer(executionId, new WorkflowStartAnswer.Queued());
        }

        if (GrainMoves.Target(silos) is not { } target)
        {
            DeactivateOnIdle();
            return;
        }

        using (GrainMoves.Toward(target))
        {
            MigrateOnIdle();
        }
    }
}
