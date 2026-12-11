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
        var findings = new List<string>();
        await CollectAsync(db, db.PluginInstallations, row => row.PluginTypeId, findings, cancellationToken);
        await CollectAsync(db, db.PluginInstances, row => row.PluginTypeId, findings, cancellationToken);
        await CollectAsync(db, db.PluginGrants, row => row.PluginTypeId, findings, cancellationToken);
        await CollectAsync(db, db.PluginAutoUpdateSubscriptions, row => row.PluginTypeId, findings, cancellationToken);
        await CollectAsync(workloads, workloads.WorkloadGroups, row => row.GroupId, findings, cancellationToken);
        await CollectAsync(workloads, workloads.WorkloadInstances, row => row.GroupId, findings, cancellationToken);
        if (findings.Count == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"The database holds plugin type ids that are not canonical ({PluginTypeIdForm.Rule}): {string.Join("; ", findings)}. "
            + "This release compares plugin type ids exactly and does not start over them. Uninstall the listed plugin types "
            + "with the release that installed them, deleting their instances first, and install a release whose pluginTypeId is "
            + "lower case. Do not rewrite the values in place: secrets and workloads are keyed by the id as stored. "
            + "Then start this release again.");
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
