using Reeve.Application.Generations;
using Reeve.Infrastructure.Workflows.Reconciling;

namespace Reeve.Infrastructure.IntegrationTests.Workflows;

internal sealed class StoredWorkflowDefinitions(string connectionString) : IConfigView<WorkflowDefinitionState>
{
    public WorkflowDefinitionState TryGet()
    {
        using var database = TestDbContextFactory.WorkflowContext(connectionString);
        return WorkflowDefinitionState.Build(
            WorkflowDefinitionStateLoader.Rows(database.Workflows).ToList(),
            []);
    }
}
