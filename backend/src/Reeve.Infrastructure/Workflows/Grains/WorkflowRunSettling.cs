#pragma warning disable RWMACHINE001

using Orleans;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Grains;

[GenerateSerializer, Alias("reeve.workflow.WorkflowRunSettling")]
public enum WorkflowRunSettling
{
    Finished,
    Parked,
    Moved,
    Missing,
}

internal static class WorkflowRunSettlings
{
    public static WorkflowRunSettling? Of(Guid executionId, MachineRunRow? row) => row switch
    {
        null => WorkflowRunSettling.Missing,
        { State: MachineRunState.Finished } => WorkflowRunSettling.Finished,
        { State: MachineRunState.Parked, ParkedKind: MachineRunParkedKind.Trigger or MachineRunParkedKind.Recheck } =>
            WorkflowRunSettling.Parked,
        { State: MachineRunState.Parked or MachineRunState.Running } => null,
        { State: MachineRunState.Admitted or MachineRunState.Queued or MachineRunState.RestartPending } =>
            throw new InvalidOperationException(
                $"Run {executionId} holds no place yet ({row.State}). Wait for its place before waiting for its outcome."),
        _ => throw new InvalidOperationException($"Unknown run state {row.State}."),
    };
}
