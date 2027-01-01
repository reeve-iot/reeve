using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application.Scenes;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal static class SceneBridgeExposureStore
{
    public static async Task UpsertAsync(ReeveDbContext db, Guid sceneId, bool isExposed, CancellationToken ct)
    {
        try
        {
            await db.SceneBridgeExposures
                .Upsert(new SceneBridgeExposure(sceneId, isExposed))
                .On(exposure => exposure.SceneId)
                .RunAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new SceneNotFoundException(sceneId);
        }
    }
}
