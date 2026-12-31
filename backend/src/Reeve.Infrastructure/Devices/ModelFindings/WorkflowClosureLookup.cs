using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed class WorkflowClosureLookup
{
    private readonly IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> targets;

    private WorkflowClosureLookup(IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> targets) => this.targets = targets;

    public static WorkflowClosureLookup FromPublished(IEnumerable<(Guid WorkflowId, string? DefinitionJson)> published)
    {
        var map = new Dictionary<Guid, IReadOnlyList<Guid>>();
        foreach (var (workflowId, definitionJson) in published)
        {
            if (WorkflowVersionView.Read(workflowId, definitionJson) is { } view
                && StaticSubWorkflowClosure.TargetsOf(view.Trace) is { Count: > 0 } found)
                map[workflowId] = found;
        }

        return new WorkflowClosureLookup(map);
    }

    public static async Task<WorkflowClosureLookup> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        await using var workflowDb = WorkflowContextOver(db);
        if (db.Database.GetCommandTimeout() is { } timeout)
            workflowDb.Database.SetCommandTimeout(timeout);
        if (db.Database.CurrentTransaction is { } transaction)
            await workflowDb.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken).ConfigureAwait(false);

        return await LoadAsync(workflowDb, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<WorkflowClosureLookup> LoadAsync(WorkflowDbContext workflowDb, CancellationToken cancellationToken)
    {
        var rows = await (from workflow in workflowDb.Workflows
                join version in workflowDb.WorkflowVersions on workflow.CurrentVersionId equals version.Id
                where EF.Functions.ILike(PostgresJsonFunctions.ToText(version.DefinitionJson), SubWorkflowPattern)
                select new { version.WorkflowId, version.DefinitionJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return FromPublished(rows.Select(row => (row.WorkflowId, (string?)row.DefinitionJson)));
    }

    internal static WorkflowDbContext WorkflowContextOver(ReeveDbContext db)
    {
        var application = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider
            ?? throw new InvalidOperationException(
                "The host context was not built by the application's DbContext registration, so the workflow context cannot be derived from its options.");
        var builder = new DbContextOptionsBuilder<WorkflowDbContext>(application.GetRequiredService<DbContextOptions<WorkflowDbContext>>())
            .UseNpgsql(db.Database.GetDbConnection())
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        return new WorkflowDbContext(builder.Options);
    }

    private const string SubWorkflowPattern = "%" + WorkflowGraphHelpers.SubWorkflowBlockTypeId + "%";

    public IReadOnlyList<Guid> Of(Guid root) =>
        StaticSubWorkflowClosure.Of(root, id => targets.TryGetValue(id, out var found) ? found : []);

    public IReadOnlySet<Guid> RootsReaching(IReadOnlyCollection<Guid> workflowIds)
    {
        var reaching = new HashSet<Guid>(workflowIds);
        if (workflowIds.Count == 0) return reaching;
        foreach (var caller in targets.Keys)
            if (Of(caller).Any(workflowIds.Contains)) reaching.Add(caller);
        return reaching;
    }
}
