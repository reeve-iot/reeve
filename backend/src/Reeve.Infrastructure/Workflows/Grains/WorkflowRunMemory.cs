using Orleans;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed record StoredRun(MachineRunRow Row, byte[] Image);

internal sealed class WorkflowRunMemory
{
    private volatile StoredRun? latest;

    public StoredRun? Latest => latest;

    public void Read(MachineRunSnapshot? snapshot) =>
        latest = snapshot is null ? null : new StoredRun(snapshot.Row, snapshot.Image);

    public void Committed(MachineRunCommit commit, MachineRunCommitResult result) => latest = result switch
    {
        MachineRunCommitResult.Committed committed => new StoredRun(committed.Row, commit.Image),
        MachineRunCommitResult.PlaceTaken taken when latest is { } known => known with { Row = taken.Current },
        _ => null,
    };
}

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowRunEnding")]
public sealed record WorkflowRunEnding([property: Id(0)] byte[] Image)
{
    internal static WorkflowRunEnding? Of(StoredRun? stored) =>
        stored is { Row: { State: MachineRunState.Finished, GrantedAt: not null }, Image: var image } && WorkflowRunGrantMark.Carries(image)
            ? new WorkflowRunEnding(image)
            : null;
}
