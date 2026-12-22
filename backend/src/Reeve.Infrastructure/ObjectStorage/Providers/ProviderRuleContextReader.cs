using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

internal static class ProviderRuleContextReader
{
    public static async Task<ProviderRuleContext> ReadAsync(
        ReeveDbContext db, IReadOnlyList<ObjectStorageProviderDefinition> providers, CancellationToken ct)
    {
        var state = await ObjectStorageAuthority.ReadAsync(db, ct).ConfigureAwait(false);
        var latest = await db.ObjectStorageMigrations
            .AsNoTracking()
            .OrderByDescending(m => m.Sequence)
            .Select(m => new { m.Id, m.SourceBackend, m.TargetBackend, m.Status })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var purged = latest is not null && await ReadPurgedMigrationAsync(db, ct).ConfigureAwait(false) == latest.Id;
        return new ProviderRuleContext(
            providers,
            state.ActiveBackend,
            latest is null ? null : new ProviderMigration(latest.SourceBackend, latest.TargetBackend, latest.Status, purged));
    }

    private static async Task<Guid?> ReadPurgedMigrationAsync(ReeveDbContext db, CancellationToken ct)
    {
        var raw = await db.RuntimeSettings
            .AsNoTracking()
            .Where(r => r.Category == ObjectStorageStateCache.RuntimeSettingsCategory && r.Key == ObjectStorageStateCache.PurgedMigrationKey)
            .Select(r => r.Value)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.String
                && Guid.TryParse(doc.RootElement.GetString(), out var id) ? id : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
