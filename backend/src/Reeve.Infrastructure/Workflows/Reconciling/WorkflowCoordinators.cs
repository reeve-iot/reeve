using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Workflows.Reconciling;

internal interface IWorkflowCoordinators
{
    IReadOnlyList<Guid> Forget(Guid workflowId);
}

internal sealed class EngineWorkflowCoordinators(WorkflowEngine engine) : IWorkflowCoordinators
{
    public IReadOnlyList<Guid> Forget(Guid workflowId) => engine.ForgetWorkflow(workflowId);
}
