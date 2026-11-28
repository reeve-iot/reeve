using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers.Reconciling;

internal static class HelperStateLoader
{
    internal static async Task<(List<HelperRow> Helpers, List<(Guid HelperId, string Key)> Dependencies)> LoadAsync(
        ReeveDbContext db, CancellationToken cancellationToken)
    {
        var helpers = await db.Helpers.AsNoTracking()
            .Select(row => new HelperRow(row.Id, row.Name, row.AttachedToLogicalDeviceId))
            .ToListAsync(cancellationToken);
        var dependencies = await db.HelperExpressionDependencies.AsNoTracking()
            .Select(row => new ValueTuple<Guid, string>(row.HelperId, row.DependencyKey))
            .ToListAsync(cancellationToken);
        return (helpers, dependencies);
    }
}
