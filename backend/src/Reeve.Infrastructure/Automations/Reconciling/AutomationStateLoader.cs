using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations.Reconciling;

internal sealed record AutomationRows(List<AutomationRow> Automations, List<TriggerRow> Triggers);

internal static class AutomationStateLoader
{
    internal static ConfigParts<ReeveDbContext, AutomationRows> Parts { get; } = new(
        new AutomationRows([], []),
        new(
            [typeof(Automation), typeof(AutomationHold)],
            async (db, rows, ct) => rows with { Automations = await ReadAutomationsAsync(db, ct).ConfigureAwait(false) }),
        new(
            [typeof(AutomationTrigger)],
            async (db, rows, ct) => rows with { Triggers = await ReadTriggersAsync(db, ct).ConfigureAwait(false) }));

    internal static Task<AutomationRows> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        Parts.ReadAsync(db, null, null, cancellationToken);

    private static Task<List<AutomationRow>> ReadAutomationsAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var running = db.Automations.Where(AutomationRun.Rule);
        return db.Automations.AsNoTracking().OrderBy(row => row.Id)
            .Select(row => new AutomationRow(
                row.Id, row.Name, running.Any(candidate => candidate.Id == row.Id), row.WorkflowId, row.InputParametersJson,
                row.IsDebugMode, row.CreatedByUserId, row.TriggerMatchMode))
            .ToListAsync(cancellationToken);
    }

    private static Task<List<TriggerRow>> ReadTriggersAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.AutomationTriggers.AsNoTracking().OrderBy(row => row.Id)
            .Select(row => new TriggerRow(row.Id, row.AutomationId, row.TriggerTypeId, row.ConfigurationJson, row.IsEnabled))
            .ToListAsync(cancellationToken);
}
