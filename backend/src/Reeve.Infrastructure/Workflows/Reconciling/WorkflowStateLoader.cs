using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Workflows.Reconciling;

internal static class WorkflowStateLoader
{
    internal static async Task<List<Guid>> LoadAsync(
        WorkflowDbContext workflows, CancellationToken cancellationToken)
    {
        var rows = await workflows.Workflows.AsNoTracking()
            .Select(row => row.Id)
            .Order()
            .ToListAsync(cancellationToken);
        return rows;
    }
}
