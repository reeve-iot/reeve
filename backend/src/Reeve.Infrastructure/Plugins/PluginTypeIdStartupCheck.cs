using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginTypeIdStartupCheck
{
    internal static async Task RunAsync(ReeveDbContext db, WorkloadsDbContext workloads, CancellationToken cancellationToken)
    {
        var installed = new List<string>();
        await CollectAsync(db, db.PluginInstallations, row => row.PluginTypeId, installed, cancellationToken);
        await CollectAsync(db, db.PluginInstances, row => row.PluginTypeId, installed, cancellationToken);
        await CollectAsync(workloads, workloads.WorkloadInstances, row => row.GroupId, installed, cancellationToken);

        var references = new List<string>();
        await CollectAsync(db, db.PluginGrants, row => row.PluginTypeId, references, cancellationToken);
        await CollectAsync(db, db.PluginAutoUpdateSubscriptions, row => row.PluginTypeId, references, cancellationToken);
        await CollectAsync(workloads, workloads.WorkloadGroups, row => row.GroupId, references, cancellationToken);

        if (installed.Count == 0 && references.Count == 0)
        {
            return;
        }

        var remedies = new List<string>();
        if (installed.Count > 0)
        {
            remedies.Add(
                $"Installed plugins and their instances and workloads: {string.Join("; ", installed)}. Delete the instances "
                + "and uninstall these plugin types with the release that installed them, then install a release whose "
                + "pluginTypeId is lower case. Do not rewrite these values: plugin secrets and workloads are keyed by them.");
        }

        if (references.Count > 0)
        {
            remedies.Add(
                $"Rows that only refer to a plugin type: {string.Join("; ", references)}. Rewrite each value to the "
                + "lower-case id the installed plugin declares, or delete the row when no such plugin is installed; "
                + "nothing else is keyed by them.");
        }

        throw new InvalidOperationException(
            $"The database holds plugin type ids that are not canonical ({PluginTypeIdForm.Rule}). This release compares "
            + $"plugin type ids exactly and does not start over them. {string.Join(" ", remedies)} Then run the migration again.");
    }

    private static async Task CollectAsync<TEntity>(
        DbContext db, IQueryable<TEntity> rows, Expression<Func<TEntity, string>> typeId, List<string> findings,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var stored = await rows.AsNoTracking().Select(typeId).Distinct().ToListAsync(cancellationToken);
        var nonCanonical = stored.Where(id => !PluginTypeIdForm.IsCanonical(id)).Order(StringComparer.Ordinal).ToList();
        if (nonCanonical.Count == 0)
        {
            return;
        }

        var table = db.Model.FindEntityType(typeof(TEntity))!;
        findings.Add($"{table.GetSchema()}.{table.GetTableName()} {string.Join(", ", nonCanonical.Select(id => $"'{id}'"))}");
    }
}
