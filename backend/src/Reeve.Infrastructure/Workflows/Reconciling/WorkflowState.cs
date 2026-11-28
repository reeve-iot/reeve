using System.Collections.Frozen;
namespace Reeve.Infrastructure.Workflows.Reconciling;

public sealed class WorkflowState
{
    private WorkflowState(FrozenSet<Guid> workflows) => Workflows = workflows;

    internal FrozenSet<Guid> Workflows { get; }

    internal IReadOnlyCollection<Guid> GoneSince(WorkflowState? previous) => previous is null
        ? []
        : previous.Workflows.Where(id => !Workflows.Contains(id)).ToArray();

    internal static WorkflowState Build(IEnumerable<Guid> workflows) => new(workflows.ToFrozenSet());
}
