using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Workflows.Reconciling;

namespace Reeve.Infrastructure.IntegrationTests.Workflows;

internal sealed class StoredWorkflowDefinitions(string connectionString) : IConfigView<WorkflowDefinitionState>
{
    public WorkflowDefinitionState TryGet()
    {
        using var database = TestDbContextFactory.WorkflowContext(connectionString);
        return WorkflowDefinitionState.Build(
            database.Workflows.AsNoTracking().AsEnumerable().Select(row => new WorkflowRow(
                row.Id, row.Name, row.CreatedByUserId, row.CurrentVersionId, row.ImportWarningsJson,
                row.ExecutionTimeoutSeconds, row.RetryPolicyJson, row.Mode, row.MaxConcurrentRuns, row.MaxQueuedRuns,
                row.OverflowBehavior)).ToList(),
            []);
    }
}
