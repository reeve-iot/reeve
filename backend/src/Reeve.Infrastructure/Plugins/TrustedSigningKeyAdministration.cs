using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins;

internal sealed class TrustedSigningKeyAdministration(
    ReeveDbContext db,
    ITrustedKeysSource trustedKeysSource,
    IFeatureConfig<TrustedKeysConfig> trustedKeysConfig,
    IAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    ISystemClock clock,
    ILogger<PluginRepositoryService> logger,
    ITrustedKeysRevalidationSignal trustedKeysRevalidation,
    InstalledSignatureRevalidation signatureRevalidation)
{
    public async Task<IReadOnlyCollection<TrustedSigningKeyDto>> ListTrustedSigningKeysAsync(
        Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        if (trustedKeysConfig.IsManaged)
            return ManagedTrustedKeys.ToListing(await trustedKeysSource.ReadAsync(cancellationToken));

        var keys = await db.TrustedSigningKeys.AsNoTracking()
            .OrderBy(k => k.TrustedAtUtc).ThenBy(k => k.Id)
            .ToListAsync(cancellationToken);

        return keys.Select(MapTrustedKeyToDto).ToList();
    }

    public async Task<TrustedSigningKeyDto> TrustSigningKeyAsync(
        Guid actorUserId, TrustSigningKeyRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        trustedKeysConfig.EnsureWritable();

        ArgumentNullException.ThrowIfNull(request);

        var validationErrors = PluginManifestSignatureValidator.ValidatePublicKey(request.PublicKeyMlDsa65);
        if (validationErrors.Count > 0)
            throw new ArgumentException($"Invalid public key: {string.Join("; ", validationErrors)}", nameof(request));

        var key = request.PublicKeyMlDsa65.Trim();

        var existing = await db.TrustedSigningKeys
            .FirstOrDefaultAsync(k => k.PublicKeyMlDsa65 == key, cancellationToken);

        TrustedSigningKey entity;
        var reinstated = false;
        if (existing is null)
        {
            entity = new TrustedSigningKey(
                Guid.NewGuid(), key, request.SignedByIdentifier, actorUserId, clock.UtcNow, request.Note);
            db.TrustedSigningKeys.Add(entity);
        }
        else
        {
            entity = existing;
            if (!entity.IsActive)
            {
                entity.Reinstate(actorUserId, clock.UtcNow);
                reinstated = true;
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.signing_key.trusted", "TrustedSigningKey", entity.Id, new
            {
                fingerprint = PluginSigningKeyFingerprint.Compute(entity.PublicKeyMlDsa65),
                signedByIdentifier = entity.SignedByIdentifier,
                reinstated,
            }),
            cancellationToken);

        RequestSignatureRevalidation();

        return MapTrustedKeyToDto(entity);
    }

    public async Task<TrustedSigningKeyDto> RevokeTrustedSigningKeyAsync(
        Guid actorUserId, Guid trustedKeyId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        trustedKeysConfig.EnsureWritable();

        var entity = await db.TrustedSigningKeys.FirstOrDefaultAsync(k => k.Id == trustedKeyId, cancellationToken)
            ?? throw new PluginInstallFailedException("trusted_key_not_found", $"Trusted signing key '{trustedKeyId}' was not found.");

        entity.Revoke(actorUserId, clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.signing_key.revoked", "TrustedSigningKey", entity.Id, new
            {
                fingerprint = PluginSigningKeyFingerprint.Compute(entity.PublicKeyMlDsa65),
                signedByIdentifier = entity.SignedByIdentifier,
            }),
            cancellationToken);

        RequestSignatureRevalidation();

        return MapTrustedKeyToDto(entity);
    }

    private static TrustedSigningKeyDto MapTrustedKeyToDto(TrustedSigningKey key) => new(
        key.Id,
        key.PublicKeyMlDsa65,
        PluginSigningKeyFingerprint.Compute(key.PublicKeyMlDsa65),
        key.SignedByIdentifier,
        IsBuiltIn(key) ? null : key.TrustedByUserId,
        key.TrustedAtUtc,
        key.Note,
        key.IsActive,
        key.RevokedAtUtc,
        key.RevokedByUserId,
        IsBuiltIn(key) ? "builtin" : "db");

    private static bool IsBuiltIn(TrustedSigningKey key) =>
        key.TrustedByUserId == Reeve.Infrastructure.Persistence.SeedData.SeedIds.HostBuildTrusterId;

    private void RequestSignatureRevalidation()
    {
        try
        {
            trustedKeysRevalidation.Request();
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Waking the trusted-keys revalidation job failed; its periodic check revalidates the stored signatures.");
        }
    }

    internal async Task<int> RevalidateAllInstalledSignaturesAsync(TrustedKeysConfig trustedKeys, CancellationToken cancellationToken)
    {
        var repos = await db.PluginRepositories.AsNoTracking().ToListAsync(cancellationToken);

        var total = 0;
        foreach (var repo in repos)
            total += await signatureRevalidation.RevalidateInstalledSignaturesAsync(repo, cancellationToken, trustedKeys);

        return total;
    }
}
