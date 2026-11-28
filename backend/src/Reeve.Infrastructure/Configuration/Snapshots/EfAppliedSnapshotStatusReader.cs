using Microsoft.EntityFrameworkCore;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Configuration.Snapshots;

public sealed class EfAppliedSnapshotStatusReader(ReeveDbContext db) : IAppliedSnapshotStatusReader
{
    public async Task<IReadOnlyList<AppliedSnapshotFeatureStatus>> ReadAsync(CancellationToken cancellationToken = default)
    {
        var heads = await db.AppliedSnapshotHeads.AsNoTracking().OrderBy(head => head.Feature).ToListAsync(cancellationToken).ConfigureAwait(false);
        var versions = await db.AppliedSnapshotVersions.AsNoTracking()
            .Where(version => db.AppliedSnapshotHeads.Any(head => head.Feature == version.Feature && head.ActiveVersion == version.Version))
            .Select(version => new { version.Feature, version.Version, version.Sha, version.CreatedAtUtc })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return heads.Select(head =>
        {
            var active = versions.FirstOrDefault(version => version.Feature == head.Feature);
            return new AppliedSnapshotFeatureStatus(
                head.Feature,
                active is null ? null : new AppliedSnapshotActiveVersion(active.Version, active.Sha, active.CreatedAtUtc),
                head.PendingSha, head.PendingCode, head.PendingReason, head.PendingSinceUtc,
                head.EffectsError, head.EffectsFailingSinceUtc, head.ReleasedBy, head.ReleasedAtUtc);
        }).ToArray();
    }
}
