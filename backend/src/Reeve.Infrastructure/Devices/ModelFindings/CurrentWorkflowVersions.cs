using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class CurrentWorkflowVersions
{
    internal sealed record Names(string Versions, string Workflows, string VersionId, string Definition, string CurrentVersionId)
    {
        public static Names Of(IModel model)
        {
            var versions = model.FindEntityType(typeof(WorkflowVersion))!;
            var workflows = model.FindEntityType(typeof(Workflow))!;
            var versionTable = StoreObjectIdentifier.Table(versions.GetTableName()!, versions.GetSchema());
            var workflowTable = StoreObjectIdentifier.Table(workflows.GetTableName()!, workflows.GetSchema());
            static string Column(IEntityType type, StoreObjectIdentifier table, string property) => $"\"{type.FindProperty(property)!.GetColumnName(table)}\"";
            return new Names(Table(versions), Table(workflows),
                Column(versions, versionTable, nameof(WorkflowVersion.Id)),
                Column(versions, versionTable, nameof(WorkflowVersion.DefinitionJson)), Column(workflows, workflowTable, nameof(Workflow.CurrentVersionId)));
        }

        private static string Table(IEntityType type) =>
            type.GetSchema() is { } schema ? $"\"{schema}\".\"{type.GetTableName()}\"" : $"\"{type.GetTableName()}\"";

        public string FromCurrent => $"FROM {Versions} v JOIN {Workflows} w ON w.{CurrentVersionId} = v.{VersionId}";
    }

    public static async Task<IReadOnlyList<(Guid WorkflowId, string? DefinitionJson)>> MentioningAsync(
        WorkflowDbContext workflowDb, Guid id, CancellationToken cancellationToken)
    {
        var names = Names.Of(workflowDb.Model);
        var sql = $$"""
            SELECT v.{{names.VersionId}} AS "Value"
            {{names.FromCurrent}}
            WHERE v.{{names.Definition}}::text ILIKE {0}
            """;
        var versionIds = await workflowDb.Database.SqlQueryRaw<Guid>(sql, $"%{id:D}%").ToListAsync(cancellationToken);
        var found = await workflowDb.WorkflowVersions.AsNoTracking().Where(version => versionIds.Contains(version.Id))
            .Select(version => new { version.WorkflowId, version.DefinitionJson }).ToListAsync(cancellationToken);
        return found.Select(version => (version.WorkflowId, (string?)version.DefinitionJson)).ToList();
    }

    public static async Task<IReadOnlyList<Guid>> CallersOfAsync(WorkflowDbContext workflowDb, Guid calleeId, CancellationToken cancellationToken) =>
        (await CallerViewsOfAsync(workflowDb, [calleeId], cancellationToken)).Select(view => view.WorkflowId).ToList();

    public static async Task<IReadOnlyList<WorkflowVersionView>> CallerViewsOfAsync(
        WorkflowDbContext workflowDb, IReadOnlyCollection<Guid> calleeIds, CancellationToken cancellationToken)
    {
        var callers = new List<WorkflowVersionView>();
        var seen = calleeIds.ToHashSet();
        var frontier = calleeIds.ToList();
        for (var depth = 1; depth <= StaticSubWorkflowClosure.MaxDepth && frontier.Count > 0; depth++)
        {
            var next = new List<Guid>();
            foreach (var target in frontier)
            {
                foreach (var (workflowId, definitionJson) in await MentioningAsync(workflowDb, target, cancellationToken))
                {
                    if (WorkflowVersionView.Read(workflowId, definitionJson) is { } view
                        && StaticSubWorkflowClosure.TargetsOf(view.Trace).Contains(target) && seen.Add(workflowId))
                    {
                        callers.Add(view);
                        next.Add(workflowId);
                    }
                }
            }

            frontier = next;
        }

        return callers;
    }

    public static async Task<IReadOnlyList<WorkflowVersionView>> MentioningWithCallersAsync(
        WorkflowDbContext workflowDb, Guid id, CancellationToken cancellationToken)
    {
        var mentioning = (await MentioningAsync(workflowDb, id, cancellationToken))
            .Select(version => WorkflowVersionView.Read(version.WorkflowId, version.DefinitionJson)).OfType<WorkflowVersionView>().ToList();
        return [.. mentioning, .. await CallerViewsOfAsync(workflowDb, mentioning.Select(view => view.WorkflowId).ToArray(), cancellationToken)];
    }

    public static async Task<Dictionary<Guid, WorkflowVersionView?>> ClosureOfAsync(
        WorkflowDbContext workflowDb, IReadOnlyCollection<WorkflowVersionView> seeds, CancellationToken cancellationToken)
    {
        var views = seeds.ToDictionary(seed => seed.WorkflowId, seed => (WorkflowVersionView?)seed);
        var roots = views.Keys.ToArray();
        IEnumerable<Guid> Targets(Guid id) => views.TryGetValue(id, out var view) && view is not null ? StaticSubWorkflowClosure.TargetsOf(view.Trace) : [];

        while (true)
        {
            var missing = roots.SelectMany(root => StaticSubWorkflowClosure.Of(root, Targets)).Where(id => !views.ContainsKey(id)).Distinct().ToArray();
            if (missing.Length == 0)
                return views;

            var loaded = await workflowDb.Workflows.AsNoTracking().Where(workflow => missing.Contains(workflow.Id) && workflow.CurrentVersionId != null)
                .Select(workflow => new { workflow.Id, workflow.CurrentVersion!.DefinitionJson }).ToListAsync(cancellationToken);
            foreach (var id in missing)
                views[id] = null;
            foreach (var row in loaded)
                views[row.Id] = WorkflowVersionView.Read(row.Id, row.DefinitionJson);
        }
    }
}
