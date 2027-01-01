using ReeveWorkflow.Editor;

namespace Reeve.Infrastructure.Automations.Seams;

public interface IWorkflowWriteCompanion
{
    bool TakesPartIn(WorkflowWriteIntent? intent);

    Task<Func<CancellationToken, Task>> JoinAsync(CancellationToken cancellationToken);
}

public sealed class WorkflowWriteCompanionSlot
{
    public IWorkflowWriteCompanion? Current { get; private set; }

    public IDisposable Accompany(IWorkflowWriteCompanion companion)
    {
        Current = companion;
        return new Departure(this);
    }

    private sealed class Departure(WorkflowWriteCompanionSlot slot) : IDisposable
    {
        public void Dispose() => slot.Current = null;
    }
}
