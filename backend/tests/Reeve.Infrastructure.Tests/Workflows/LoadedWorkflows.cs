using Reeve.Application.Generations;
using Reeve.Infrastructure.Workflows.Reconciling;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Workflows;

internal sealed class LoadedWorkflows : IConfigView<WorkflowDefinitionState>
{
    public WorkflowDefinitionState? State { get; set; }

    public WorkflowDefinitionState? TryGet() => State;

    public static WorkflowRow Row(Guid id, WorkflowMode mode = WorkflowMode.Single) => new(
        id, "A workflow", Guid.NewGuid(), null, null, null, null, mode, 1, 10, WorkflowOverflowBehavior.Drop);
}
