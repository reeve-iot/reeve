using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public static class AutomationModelBlock
{
    private const string WorkflowObjectType = "workflow";
    private const string AutomationObjectType = "automation";

    private static IQueryable<Guid> OpenWarnings(ReeveDbContext db) =>
        db.Automations.SelectMany(
            automation => db.DeviceModelFindings.Where(finding => finding.ClearedAtUtc == null
                && finding.Severity == FindingSeverity.Warning
                && ((finding.ObjectType == AutomationObjectType && finding.ObjectId == automation.Id)
                    || (finding.ObjectType == WorkflowObjectType && finding.ObjectId == automation.WorkflowId))),
            (automation, _) => automation.Id);

    public static Task<IReadOnlyDictionary<Guid, int>> CountAsync(ReeveDbContext db,
        IReadOnlyCollection<Guid> automationIds, CancellationToken cancellationToken) =>
        CountErrorsAsync(db, automationIds, null, cancellationToken);

    internal static async Task<IReadOnlyDictionary<Guid, int>> CountErrorsAsync(ReeveDbContext db,
        IReadOnlyCollection<Guid> automationIds, WorkflowClosureLookup? loaded, CancellationToken cancellationToken)
    {
        if (automationIds.Count == 0) return new Dictionary<Guid, int>();
        var (closureOf, _) = await ClosuresOfAsync(db, automationIds, loaded, cancellationToken).ConfigureAwait(false);
        return await CountOpenErrorsAsync(db, closureOf, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyDictionary<Guid, int>> CountErrorsAsync(ReeveDbContext db,
        IReadOnlyDictionary<Guid, Guid> workflowOf, WorkflowClosureLookup closures, CancellationToken cancellationToken) =>
        workflowOf.Count == 0
            ? new Dictionary<Guid, int>()
            : await CountOpenErrorsAsync(db, workflowOf.ToDictionary(item => item.Key, item => closures.Of(item.Value)),
                cancellationToken).ConfigureAwait(false);

    private static async Task<IReadOnlyDictionary<Guid, int>> CountOpenErrorsAsync(ReeveDbContext db,
        Dictionary<Guid, IReadOnlyList<Guid>> closureOf, CancellationToken cancellationToken)
    {
        var automationIds = closureOf.Keys.ToArray();
        var workflowIds = closureOf.Values.SelectMany(closure => closure).Distinct().ToArray();
        var open = await db.DeviceModelFindings.AsNoTracking().Where(finding => finding.ClearedAtUtc == null
                && finding.Severity == FindingSeverity.Error
                && ((finding.ObjectType == AutomationObjectType && automationIds.Contains(finding.ObjectId))
                    || (finding.ObjectType == WorkflowObjectType && workflowIds.Contains(finding.ObjectId))))
            .GroupBy(finding => new { finding.ObjectType, finding.ObjectId })
            .Select(group => new { group.Key.ObjectType, group.Key.ObjectId, Count = group.Count() })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var onAutomation = open.Where(item => item.ObjectType == AutomationObjectType).ToDictionary(item => item.ObjectId, item => item.Count);
        var onWorkflow = open.Where(item => item.ObjectType == WorkflowObjectType).ToDictionary(item => item.ObjectId, item => item.Count);
        var counts = new Dictionary<Guid, int>();
        foreach (var (id, closure) in closureOf)
        {
            var count = onAutomation.GetValueOrDefault(id) + closure.Sum(workflowId => onWorkflow.GetValueOrDefault(workflowId));
            if (count > 0) counts[id] = count;
        }

        return counts;
    }

    private static async Task<(Dictionary<Guid, IReadOnlyList<Guid>> ClosureOf, Guid[] WorkflowIds)> ClosuresOfAsync(ReeveDbContext db,
        IReadOnlyCollection<Guid> automationIds, WorkflowClosureLookup? loaded, CancellationToken cancellationToken)
    {
        var workflowOf = await db.Automations.AsNoTracking().Where(automation => automationIds.Contains(automation.Id))
            .Select(automation => new { automation.Id, automation.WorkflowId }).ToDictionaryAsync(item => item.Id, item => item.WorkflowId, cancellationToken)
            .ConfigureAwait(false);
        var closures = loaded ?? await WorkflowClosureLookup.LoadAsync(db, cancellationToken).ConfigureAwait(false);
        var closureOf = workflowOf.ToDictionary(item => item.Key, item => closures.Of(item.Value));
        return (closureOf, closureOf.Values.SelectMany(closure => closure).Distinct().ToArray());
    }

    internal static async Task<Dictionary<Guid, string>> CausesAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds,
        WorkflowClosureLookup? loaded, CancellationToken cancellationToken)
    {
        var causes = new Dictionary<Guid, string>();
        if (automationIds.Count == 0) return causes;
        var (closureOf, workflowIds) = await ClosuresOfAsync(db, automationIds, loaded, cancellationToken).ConfigureAwait(false);
        var open = await db.DeviceModelFindings.AsNoTracking().Where(finding => finding.ClearedAtUtc == null
                && finding.Severity == FindingSeverity.Error
                && ((finding.ObjectType == AutomationObjectType && automationIds.Contains(finding.ObjectId))
                    || (finding.ObjectType == WorkflowObjectType && workflowIds.Contains(finding.ObjectId))))
            .OrderBy(finding => finding.CreatedAtUtc).ThenBy(finding => finding.Id)
            .Select(finding => new { finding.ObjectType, finding.ObjectId, finding.Message })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (id, closure) in closureOf)
        {
            var own = open.Where(finding => finding.ObjectId == id && finding.ObjectType == AutomationObjectType
                || finding.ObjectType == WorkflowObjectType && closure.Contains(finding.ObjectId)).ToArray();
            if (own.Length == 0) continue;
            causes[id] = own.Length == 1 ? own[0].Message : $"{own[0].Message.TrimEnd('.')} (and {own.Length - 1} more).";
        }

        return causes;
    }

    internal static async Task<List<Guid>> AutomationIdsOfWorkflowsAsync(ReeveDbContext db,
        IReadOnlyCollection<Guid> workflowIds, WorkflowClosureLookup? loaded, CancellationToken cancellationToken)
    {
        if (workflowIds.Count == 0) return [];
        var closures = loaded ?? await WorkflowClosureLookup.LoadAsync(db, cancellationToken).ConfigureAwait(false);
        var roots = closures.RootsReaching(workflowIds).ToArray();
        return await db.Automations.AsNoTracking().Where(automation => roots.Contains(automation.WorkflowId))
            .Select(automation => automation.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyDictionary<Guid, int>> CountWarningsAsync(ReeveDbContext db,
        IReadOnlyCollection<Guid> automationIds, CancellationToken cancellationToken) =>
        await OpenWarnings(db).Where(id => automationIds.Contains(id)).GroupBy(id => id)
            .Select(group => new { Id = group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Id, item => item.Count, cancellationToken);

    public static async Task LockAsync(ReeveDbContext db, IEnumerable<Guid> automationIds, CancellationToken cancellationToken)
    {
        foreach (var id in automationIds.Distinct().Order())
            await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM automation.automations WHERE \"Id\" = {0} FOR UPDATE", new object[] { id }, cancellationToken)
                .ConfigureAwait(false);
    }

    public static async Task RefreshAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds, CancellationToken cancellationToken)
    {
        foreach (var entry in db.ChangeTracker.Entries<Automation>().Where(entry => entry.State == EntityState.Unchanged
                     && automationIds.Contains(entry.Entity.Id)).ToList())
            await entry.ReloadAsync(cancellationToken).ConfigureAwait(false);
    }
}
