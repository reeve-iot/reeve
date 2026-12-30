using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations.Reconciling;

internal static class AutomationStateLoader
{
    internal static async Task<(List<AutomationRow> Automations, List<TriggerRow> Triggers)> LoadAsync(
        ReeveDbContext db, CancellationToken cancellationToken)
    {
        var automations = await db.Automations.AsNoTracking().OrderBy(row => row.Id)
            .Select(row => new AutomationRow(
                row.Id, row.Name, row.IsEnabled, row.WorkflowId, row.InputParametersJson, row.IsDebugMode, row.CreatedByUserId,
                row.TriggerMatchMode))
            .ToListAsync(cancellationToken);
        var triggers = await db.AutomationTriggers.AsNoTracking().OrderBy(row => row.Id)
            .Select(row => new TriggerRow(row.Id, row.AutomationId, row.TriggerTypeId, row.ConfigurationJson, row.IsEnabled))
            .ToListAsync(cancellationToken);
        return (automations, triggers);
    }
}
