using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Devices.MissingReferences;

internal static class ObjectMentions
{
    public static async Task<IReadOnlyList<(HomeObjectKind Kind, Guid[] Ids)>> OfAsync(ReeveDbContext db, WorkflowDbContext workflowDb,
        HomeObjectKind kind, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var automations = await AutomationsAsync(db, workflowDb, ids, cancellationToken).ConfigureAwait(false);
        return [(HomeObjectKind.Automation, automations), .. await BesideAutomationsAsync(db, kind, ids, cancellationToken).ConfigureAwait(false)];
    }

    public static async Task<IReadOnlyList<(HomeObjectKind Kind, Guid[] Ids)>> BesideAutomationsAsync(ReeveDbContext db,
        HomeObjectKind kind, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var scenes = kind == HomeObjectKind.Device
            ? await db.SceneDeviceActions.AsNoTracking().Where(action => ids.Contains(action.LogicalDeviceId))
                .Select(action => action.SceneId).Distinct().ToArrayAsync(cancellationToken).ConfigureAwait(false)
            : [];
        var patterns = ids.Select(id => $"%{id:D}%").ToArray();
        var dashboards = await db.SharedDashboards.AsNoTracking()
            .Where(dashboard => patterns.Any(pattern => EF.Functions.ILike(PostgresJsonFunctions.ToText(dashboard.DefinitionJson), pattern)))
            .Select(dashboard => dashboard.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var helpers = await HelpersAsync(db, ids, cancellationToken).ConfigureAwait(false);
        return
        [
            (HomeObjectKind.Scene, scenes),
            (HomeObjectKind.Dashboard, dashboards),
            (HomeObjectKind.Helper, helpers),
        ];
    }

    public static async Task<Guid[]> HelpersAsync(ReeveDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var patterns = ids.Select(id => $"%{id:N}%").ToArray();
        return await db.HelperExpressionDependencies.AsNoTracking()
            .Where(dependency => patterns.Any(pattern => EF.Functions.ILike(dependency.DependencyKey, pattern)))
            .Select(dependency => dependency.HelperId).Distinct().ToArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Guid[]> AutomationsAsync(ReeveDbContext db, WorkflowDbContext workflowDb, IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken)
    {
        var patterns = ids.Select(id => $"%{id:D}%").ToArray();
        var naming = await (from workflow in workflowDb.Workflows.AsNoTracking()
                join version in workflowDb.WorkflowVersions.AsNoTracking() on workflow.Id equals version.WorkflowId
                where workflow.CurrentVersionId == version.Id
                    && patterns.Any(pattern => EF.Functions.ILike(PostgresJsonFunctions.ToText(version.DefinitionJson), pattern))
                select workflow.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var workflowIds = new HashSet<Guid>(naming);
        var callers = await CurrentWorkflowVersions.CallerViewsOfAsync(workflowDb, naming, cancellationToken).ConfigureAwait(false);
        workflowIds.UnionWith(callers.Select(caller => caller.WorkflowId));
        var bound = workflowIds.ToArray();
        var byTrigger = db.AutomationTriggers.AsNoTracking()
            .Where(trigger => patterns.Any(pattern => EF.Functions.ILike(PostgresJsonFunctions.ToText(trigger.ConfigurationJson), pattern)))
            .Select(trigger => trigger.AutomationId);
        return await db.Automations.AsNoTracking()
            .Where(automation => bound.Contains(automation.WorkflowId) || byTrigger.Contains(automation.Id)
                || (automation.InputParametersJson != null
                    && patterns.Any(pattern => EF.Functions.ILike(automation.InputParametersJson, pattern))))
            .Select(automation => automation.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);
    }
}
