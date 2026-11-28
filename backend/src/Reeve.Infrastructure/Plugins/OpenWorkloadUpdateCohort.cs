using Microsoft.EntityFrameworkCore;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal static class OpenWorkloadUpdateCohort
{
    internal static Task<WorkloadUpdateIntent?> FindMemberAsync(
        WorkloadsDbContext db,
        IReadOnlyCollection<Guid> instanceIds,
        CancellationToken cancellationToken) =>
        db.WorkloadUpdateIntents.AsNoTracking()
            .Where(intent => instanceIds.Contains(intent.GroupInstanceId)
                && intent.CohortId != null
                && intent.CompletedAtUtc == null)
            .FirstOrDefaultAsync(cancellationToken);
}
