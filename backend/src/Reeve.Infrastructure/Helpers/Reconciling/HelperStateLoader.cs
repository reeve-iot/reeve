using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers.Reconciling;

internal sealed record HelperRows(List<HelperRow> Helpers, List<(Guid HelperId, string Key)> Dependencies);

internal static class HelperStateLoader
{
    internal static ConfigParts<ReeveDbContext, HelperRows> Parts { get; } = new(
        new HelperRows([], []),
        new([typeof(Helper)], async (db, rows, ct) => rows with { Helpers = await ReadHelpersAsync(db, ct).ConfigureAwait(false) }),
        new(
            [typeof(HelperExpressionDependency)],
            async (db, rows, ct) => rows with { Dependencies = await ReadDependenciesAsync(db, ct).ConfigureAwait(false) }));

    internal static Task<HelperRows> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        Parts.ReadAsync(db, null, null, cancellationToken);

    private static Task<List<HelperRow>> ReadHelpersAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.Helpers.AsNoTracking().OrderBy(row => row.Id)
            .Select(row => new HelperRow(
                row.Id, row.Name, row.AttachedToLogicalDeviceId, row.ExpressionBody, row.EvaluationDebounceMs, row.Type,
                row.ResultType, row.ConfigJson, row.DisplayName))
            .ToListAsync(cancellationToken);

    private static Task<List<(Guid HelperId, string Key)>> ReadDependenciesAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.HelperExpressionDependencies.AsNoTracking().OrderBy(row => row.HelperId).ThenBy(row => row.DependencyKey)
            .Select(row => new ValueTuple<Guid, string>(row.HelperId, row.DependencyKey))
            .ToListAsync(cancellationToken);
}
