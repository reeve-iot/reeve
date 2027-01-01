using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Operations;

internal static class OpenPluginOperations
{
    public static async Task<PluginOperation?> OwningIntentAsync(
        this IQueryable<PluginOperation> operations, Guid intentId, CancellationToken cancellationToken)
    {
        var open = await operations
            .Where(operation => operation.FinishedUtc == null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return open.SingleOrDefault(operation => operation.WorkloadUpdateIntentIds.Contains(intentId));
    }
}
