using System.Text.Json;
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

    public static async Task<bool> IsBlockedAsync(ReeveDbContext db, Guid automationId, CancellationToken cancellationToken) =>
        (await CountAsync(db, [automationId], cancellationToken).ConfigureAwait(false)).ContainsKey(automationId);

    public static Task<IReadOnlyDictionary<Guid, int>> CountAsync(ReeveDbContext db,
        IReadOnlyCollection<Guid> automationIds, CancellationToken cancellationToken) =>
        CountErrorsAsync(db, automationIds, null, null, cancellationToken);

    public static Task<IReadOnlyDictionary<Guid, int>> CountOnDeviceAsync(ReeveDbContext db, Guid deviceId,
        IReadOnlyCollection<Guid> automationIds, CancellationToken cancellationToken) =>
        CountErrorsAsync(db, automationIds, deviceId, null, cancellationToken);

    internal static Task<IReadOnlyDictionary<Guid, int>> CountOnDeviceAsync(ReeveDbContext db, Guid deviceId,
        IReadOnlyCollection<Guid> automationIds, WorkflowClosureLookup closures, CancellationToken cancellationToken) =>
        CountErrorsAsync(db, automationIds, deviceId, closures, cancellationToken);

    private static async Task<IReadOnlyDictionary<Guid, int>> CountErrorsAsync(ReeveDbContext db,
        IReadOnlyCollection<Guid> automationIds, Guid? deviceId, WorkflowClosureLookup? loaded, CancellationToken cancellationToken)
    {
        if (automationIds.Count == 0) return new Dictionary<Guid, int>();
        var (closureOf, workflowIds) = await ClosuresOfAsync(db, automationIds, loaded, cancellationToken).ConfigureAwait(false);
        var open = await db.DeviceModelFindings.AsNoTracking().Where(finding => finding.ClearedAtUtc == null
                && finding.Severity == FindingSeverity.Error
                && (deviceId == null || finding.DeviceId == deviceId)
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

    private static async Task<Dictionary<Guid, string>> CausesAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds,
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

    public static async Task<IReadOnlyList<DisabledAutomation>> ApplyAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds,
        DateTimeOffset now, CancellationToken cancellationToken) =>
        (await ApplyScanAsync(db, automationIds, now, ModelScanKind.Other, null, cancellationToken).ConfigureAwait(false)).Disabled;

    public static Task<ModelBlockOutcome> ApplyScanAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds,
        DateTimeOffset now, ModelScanKind scan, IReadOnlyDictionary<Guid, int>? blockingBefore, CancellationToken cancellationToken) =>
        ApplyScanAsync(db, automationIds, now, scan, blockingBefore, null, cancellationToken);

    internal static async Task<ModelBlockOutcome> ApplyScanAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds,
        DateTimeOffset now, ModelScanKind scan, IReadOnlyDictionary<Guid, int>? blockingBefore, WorkflowClosureLookup? closures,
        CancellationToken cancellationToken)
    {
        var disabled = new List<DisabledAutomation>();
        var resumed = new List<ResumedAutomation>();
        if (automationIds.Count == 0) return new ModelBlockOutcome(disabled, resumed);
        await using (var write = await AutomationRowWrite.BeginAsync(db, automationIds, cancellationToken).ConfigureAwait(false))
        {
            closures ??= await WorkflowClosureLookup.LoadAsync(db, cancellationToken).ConfigureAwait(false);
            var blocked = await CountErrorsAsync(db, automationIds, null, closures, cancellationToken).ConfigureAwait(false);
            var causes = await CausesAsync(db, blocked.Keys.ToArray(), closures, cancellationToken).ConfigureAwait(false);
            foreach (var automation in await db.Automations.Where(item => automationIds.Contains(item.Id)).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                if (blocked.ContainsKey(automation.Id))
                {
                    var cause = causes.GetValueOrDefault(automation.Id);
                    if (automation.DisableForDeviceModel(now, cause)) disabled.Add(new DisabledAutomation(automation.Id, automation.Name, cause));
                    else automation.RefreshModelDisableDetail(cause);
                    continue;
                }

                if (AutomaticResume.ShouldResume(automation.ModelResumeEligible, scan, blockingBefore?.GetValueOrDefault(automation.Id) ?? 0, 0))
                {
                    automation.ResumeAfterModelDisable(now);
                    db.AuditEntries.Add(ResumedAudit(automation, now));
                    resumed.Add(new ResumedAutomation(automation.Id, automation.Name, now));
                }
                else automation.ClearModelDisable();
            }
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return new ModelBlockOutcome(disabled, resumed);
    }

    internal static async Task<IReadOnlyList<DisabledAutomation>> ApplyLockingClosureAsync(ReeveDbContext db,
        IReadOnlyCollection<Guid> automationIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (automationIds.Count == 0) return [];
        var roots = await db.Automations.AsNoTracking().Where(automation => automationIds.Contains(automation.Id))
            .Select(automation => automation.WorkflowId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
        await using var write = await AutomationRowWrite.BeginAsync(db, automationIds, cancellationToken,
            () => DeviceModelAdvisoryLocks.AcquireClosureOfAsync(db, roots, cancellationToken)).ConfigureAwait(false);
        var disabled = (await ApplyScanAsync(db, automationIds, now, ModelScanKind.Other, null, cancellationToken).ConfigureAwait(false)).Disabled;
        await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        return disabled;
    }

    internal static async Task<IReadOnlyList<DisabledAutomation>> ApplyForWorkflowsAsync(ReeveDbContext db,
        IReadOnlyCollection<Guid> workflowIds, DateTimeOffset now, CancellationToken cancellationToken) =>
        await ApplyLockingClosureAsync(db,
            await AutomationIdsOfWorkflowsAsync(db, workflowIds, null, cancellationToken).ConfigureAwait(false), now, cancellationToken).ConfigureAwait(false);

    private static AuditEntry ResumedAudit(Automation automation, DateTimeOffset now) => new(Guid.NewGuid(), null, "automation.resumed", "Automation",
        $"automation.resumed on Automation ({automation.Id})", JsonSerializer.Serialize(new { Reason = AutomationDisabledReasons.DeviceModel }), now);

    public static async Task ReleaseUnblockedAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var ids = await db.Automations.AsNoTracking().Where(automation => automation.ModelDisabledAtUtc != null)
            .Select(automation => automation.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        await ApplyAsync(db, ids, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    public static void ClearResumeMarker(ReeveDbContext db, Automation automation)
    {
        var entry = db.Entry(automation);
        if (entry.State == EntityState.Detached)
            throw new InvalidOperationException("The automation is not tracked by this context, so the marker clear would never be written.");
        automation.ClearResumeMarker();
        entry.Property(item => item.ModelResumeEligible).IsModified = true;
    }

    public static async Task RefreshAsync(ReeveDbContext db, IReadOnlyCollection<Guid> automationIds, CancellationToken cancellationToken)
    {
        foreach (var entry in db.ChangeTracker.Entries<Automation>().Where(entry => entry.State == EntityState.Unchanged
                     && automationIds.Contains(entry.Entity.Id)).ToList())
            await entry.ReloadAsync(cancellationToken).ConfigureAwait(false);
    }
}

public sealed record ModelBlockOutcome(IReadOnlyList<DisabledAutomation> Disabled, IReadOnlyList<ResumedAutomation> Resumed);
