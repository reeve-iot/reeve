using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.Blueprints;

internal static class BlueprintInstallHistory
{
    public static BlueprintInstall? StageVersionMove(
        ReeveDbContext db,
        ISystemClock clock,
        BlueprintInstallation installation,
        string versionBefore,
        string versionAfter)
    {
        if (string.Equals(versionBefore, versionAfter, StringComparison.Ordinal))
            return null;

        var install = new BlueprintInstall(
            id: Guid.NewGuid(),
            repositoryId: installation.RepositoryId,
            blueprintSlug: installation.BlueprintId,
            version: versionAfter,
            installedAtUtc: clock.UtcNow,
            installedByUserId: installation.InstalledByUserId);
        db.BlueprintInstalls.Add(install);
        return install;
    }

    public static async Task WriteSnapshotAsync(
        IObjectStorage storage, BlueprintInstall install, MarketplaceInstallSnapshot snapshot, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot));
        await storage.PutBytesAsync(install.ObjectStorageKey, bytes, options: null, cancellationToken).ConfigureAwait(false);
    }

    public static async Task PruneAsync(
        ReeveDbContext db,
        ISystemClock clock,
        int keepCount,
        Guid repositoryId,
        string blueprintSlug,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var allInstalls = await db.BlueprintInstalls
            .Where(i => i.RepositoryId == repositoryId && i.BlueprintSlug == blueprintSlug && !i.IsDeleted
                && i.InstalledByUserId == userId)
            .OrderByDescending(i => i.InstalledAtUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (allInstalls.Count <= keepCount)
            return;

        var now = clock.UtcNow;
        foreach (var install in allInstalls.Skip(keepCount))
            install.SoftDelete(now);

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
