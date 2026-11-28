using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authorization;

public sealed class PatScopeDeviceLookup(ReeveDbContext dbContext) : IPatScopeDeviceLookup
{
    private readonly ReeveDbContext dbContext = dbContext;

    public async Task<IReadOnlyCollection<Guid>> FindMissingDeviceIdsAsync(
        IReadOnlyCollection<Guid> candidateIds,
        CancellationToken cancellationToken = default)
    {
        if (candidateIds.Count == 0)
        {
            return Array.Empty<Guid>();
        }

        var ids = candidateIds.Distinct().ToArray();
        var existing = await dbContext.LogicalDevices
            .AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            .Select(d => d.Id)
            .ToListAsync(cancellationToken);

        return ids.Except(existing).ToArray();
    }

    public async Task<IReadOnlyCollection<Guid>> FindMissingGroupIdsAsync(
        IReadOnlyCollection<Guid> candidateIds,
        CancellationToken cancellationToken = default)
    {
        if (candidateIds.Count == 0)
        {
            return Array.Empty<Guid>();
        }

        var ids = candidateIds.Distinct().ToArray();
        var existing = await dbContext.Rooms
            .AsNoTracking()
            .Where(r => ids.Contains(r.Id))
            .Select(r => r.Id)
            .ToListAsync(cancellationToken);

        return ids.Except(existing).ToArray();
    }
}
