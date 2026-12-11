using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Blueprints;

internal static class BlueprintWorkflowSwitch
{
    public static async Task SetEnabledAsync(ReeveDbContext db, Guid workflowId, bool enabled, CancellationToken cancellationToken)
    {
        var state = await db.WorkflowEnabledStates.FirstOrDefaultAsync(s => s.WorkflowId == workflowId, cancellationToken);
        if (state is null)
            db.WorkflowEnabledStates.Add(new WorkflowEnabledState(workflowId, enabled));
        else
            state.SetEnabled(enabled);
    }
}
