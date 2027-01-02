using ReeveWorkflow.Editor;

namespace Reeve.Infrastructure.Automations.Seams;

public interface IWorkflowWriteCompanion
{
    bool TakesPartIn(WorkflowWriteIntent? intent);

    Task<Func<CancellationToken, Task>> JoinAsync(CancellationToken cancellationToken);
}

public sealed class WorkflowWriteCompanionSlot
{
    private IReadOnlyList<IWorkflowWriteCompanion> current = [];

    public IWorkflowWriteCompanion? For(WorkflowWriteIntent? intent) =>
        current.FirstOrDefault(companion => companion.TakesPartIn(intent));

    public IDisposable Accompany(params IWorkflowWriteCompanion[] companions)
    {
        current = companions;
        return new Departure(this);
    }

    private sealed class Departure(WorkflowWriteCompanionSlot slot) : IDisposable
    {
        public void Dispose() => slot.current = [];
    }
}
