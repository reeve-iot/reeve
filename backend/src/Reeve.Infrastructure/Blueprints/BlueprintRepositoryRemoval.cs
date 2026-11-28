using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.ObjectStorage;

namespace Reeve.Infrastructure.Blueprints;

internal static class BlueprintRepositoryRemoval
{
    public static async Task<IReadOnlyList<string>> StageAsync(
        ReeveDbContext db, BlueprintRepository repository, CancellationToken cancellationToken)
    {
        var installHistory = await db.BlueprintInstalls
            .Where(i => i.RepositoryId == repository.Id)
            .ToListAsync(cancellationToken);
        db.BlueprintInstalls.RemoveRange(installHistory);
        db.BlueprintRepositories.Remove(repository);
        return installHistory.Select(i => i.ObjectStorageKey).ToList();
    }

    public static async Task DeleteSnapshotsAsync(IObjectStorageProvider storage, IReadOnlyCollection<string> keys, ILogger logger)
    {
        if (keys.Count == 0)
            return;
        var marketplace = storage.ForCore("blueprint-marketplace");
        foreach (var key in keys)
        {
            try
            {
                await marketplace.DeleteAsync(key, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Blueprint marketplace snapshot {Key} of a removed repository was not deleted.", key);
            }
        }
    }
}
