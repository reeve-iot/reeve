using Microsoft.EntityFrameworkCore;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public static class TrustedKeysConfigLoader
{
    public static TrustedKeysConfig Build(IEnumerable<TrustedSigningKey> rows)
    {
        var ordered = rows
            .Select(k => (Row: k, Key: PluginManifestSignatureValidator.CanonicalPublicKey(k.PublicKeyMlDsa65)))
            .OrderBy(k => k.Row.TrustedAtUtc).ThenBy(k => k.Row.Id)
            .ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var trusted = new List<TrustedKeyEntry>();
        foreach (var (row, key) in ordered)
        {
            if (!row.IsActive) continue;
            if (!seen.Add(key)) continue;
            trusted.Add(new TrustedKeyEntry(key, row.SignedByIdentifier, row.Note));
        }

        var revoked = ordered.Where(k => !k.Row.IsActive).Select(k => k.Key).Distinct(StringComparer.Ordinal).ToList();
        return new TrustedKeysConfig(trusted, revoked);
    }

    public static async Task<TrustedKeysConfig> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken = default) =>
        Build(await db.TrustedSigningKeys.AsNoTracking().ToListAsync(cancellationToken));
}
