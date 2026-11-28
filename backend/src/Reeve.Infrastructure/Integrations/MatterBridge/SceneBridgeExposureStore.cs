using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application.Scenes;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal static class SceneBridgeExposureStore
{
    public static async Task UpsertAsync(ReeveDbContext db, Guid sceneId, bool isExposed, CancellationToken ct)
    {
        try
        {
            // The caller appends matter_bridge in the same transaction
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO integration.scene_bridge_exposure (scene_id, is_exposed)
                VALUES ({sceneId}, {isExposed})
                ON CONFLICT (scene_id) DO UPDATE SET is_exposed = EXCLUDED.is_exposed
                """,
                ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new SceneNotFoundException(sceneId);
        }
    }
}
