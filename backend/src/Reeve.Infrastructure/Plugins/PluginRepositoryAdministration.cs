using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Sync;
using Reeve.Workloads.Abstractions;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginRepositoryAdministration(
    ReeveDbContext db,
    ITrustedKeysSource trustedKeysSource,
    IAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    ISystemClock clock,
    Reeve.Infrastructure.Repositories.RepositoryHostPolicy hostPolicy,
    IActivePluginUpdates activeUpdates,
    IFeatureConfig<IndexesConfig> indexesConfig,
    IDeploymentCapabilities capabilities,
    IInstalledSignatureRevalidator? signatureRevalidation,
    IRepositorySyncs repositorySyncs,
    IWorkloadInstanceRepository workloads,
    ILogger<PluginRepositoryService> logger)
{
    [GeneratedRegex("^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$")]
    private static partial Regex SlugRegex { get; }

    public async Task<IReadOnlyCollection<PluginRepositoryDto>> ListRepositoriesAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        var access = await authorizationService.EnsureMayViewIntegrationsAsync(actorUserId, cancellationToken);

        var repos = await db.PluginRepositories
            .AsNoTracking()
            .OrderBy(r => r.DisplayName)
            .ToListAsync(cancellationToken);

        var trustedKeys = await trustedKeysSource.ReadAsync(cancellationToken);

        return repos.Select(r => ShownTo(access, MapRepoToDto(r, trustedKeys))).ToArray();
    }

    public async Task<PluginRepositoryDto> AddRepositoryAsync(Guid actorUserId, AddPluginRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Adding a plugin repository is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        ArgumentNullException.ThrowIfNull(request);

        var provider = ParseProvider(request.Provider);
        if (provider == PluginRepositoryProvider.Oci)
            ValidateOciReference(request.Slug);
        else if (provider == PluginRepositoryProvider.GitLab)
            ValidateGitLabSlug(request.Slug);
        else
            ValidateSlug(request.Slug);

        var existing = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Slug == request.Slug, cancellationToken);
        if (existing != null)
            throw new ArgumentException($"A plugin repository with slug '{request.Slug}' already exists.");

        if (request.CredentialId is Guid credentialId
            && !await db.RepositoryCredentials.AnyAsync(c => c.Id == credentialId, cancellationToken))
            throw new ArgumentException($"Repository credential '{credentialId}' does not exist.");
        await Reeve.Infrastructure.Repositories.RepositoryAuthorization.EnsureCredentialHostCoversAsync(
            db, request.CredentialId, PluginArtifactDownloader.CredentialAddress(provider, request.Slug), cancellationToken);

        var repo = new PluginRepository(
            Guid.NewGuid(),
            request.Slug,
            string.IsNullOrWhiteSpace(request.DisplayName) ? request.Slug : request.DisplayName,
            request.Description,
            true,
            provider,
            actorUserId,
            clock.UtcNow,
            request.CredentialId);

        db.PluginRepositories.Add(repo);
        await db.SaveChangesAsync(cancellationToken);
        _ = repositorySyncs.StartDueAsync();

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.repository.added", PluginRepositoryService.PluginRepositoryEntityType, repo.Id, new { repo.Slug, repo.DisplayName }),
            cancellationToken);

        return MapRepoToDto(repo, await trustedKeysSource.ReadAsync(cancellationToken));
    }

    public async Task DeleteRepositoryAsync(Guid actorUserId, Guid repositoryId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo == null) return;
        if (repo.OwnerIndexId is null)
            capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Removing a plugin repository is refused.");
        indexesConfig.EnsureNotOwnedByDeclared(repo.OwnerIndexId);

        if (await activeUpdates.ForRepositoryAsync(repositoryId, cancellationToken) is { } intentId)
        {
            throw PluginUpdateInProgressException.ForRepository(repositoryId, intentId);
        }

        if (await db.PluginOperations.AsNoTracking().AnyAsync(
                operation => operation.FinishedUtc == null && operation.RepositoryId == repositoryId, cancellationToken))
        {
            throw PluginUpdateInProgressException.OperationOpenForRepository(repositoryId);
        }

        await RetiredAutoUpdateSubscriptions.AuditWithRemovalAsync(db, repo, actorUserId, clock.UtcNow, cancellationToken);
        db.PluginRepositories.Remove(repo);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.repository.removed", PluginRepositoryService.PluginRepositoryEntityType, repo.Id, new { repo.Slug }),
            cancellationToken);
    }

    public async Task SyncRepositoryAsync(Guid actorUserId, Guid repositoryId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var ownerIndexId = await db.PluginRepositories
            .Where(r => r.Id == repositoryId)
            .Select(r => new { r.OwnerIndexId })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw RepositoryNotFound(repositoryId);
        if (ownerIndexId.OwnerIndexId is null)
            capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Syncing a plugin repository is refused.");

        await RunSyncAsync(repositoryId, actorUserId, cancellationToken);
    }

    public async Task SyncRepositorySystemAsync(Guid repositoryId, CancellationToken cancellationToken = default)
    {
        var exists = await db.PluginRepositories.AnyAsync(r => r.Id == repositoryId, cancellationToken);
        if (!exists)
            throw RepositoryNotFound(repositoryId);

        await RunSyncAsync(repositoryId, null, cancellationToken);
    }

    private async Task RunSyncAsync(Guid repositoryId, Guid? actorUserId, CancellationToken cancellationToken)
    {
        var result = await repositorySyncs.SyncAsync(
            RepositorySyncKind.Plugin, repositoryId, actorUserId, RepositorySyncTrigger.Requested, cancellationToken);
        switch (result)
        {
            case RepositorySyncResult.Refused { Code: not RepositorySyncFailure.DatabaseFaultCode } refused:
                throw new PluginInstallFailedException(refused.Code, refused.Message);
            case RepositorySyncResult.Failed failed:
                throw new PluginInstallFailedException(PluginRepositorySynchronizer.SyncErrorCode, failed.Message);
            default:
                result.ThrowIfNotSynced(() => RepositoryNotFound(repositoryId));
                break;
        }
    }

    private static PluginInstallFailedException RepositoryNotFound(Guid repositoryId) =>
        new(PluginRepositoryService.RepositoryNotFoundCode, $"Plugin repository '{repositoryId}' was not found.");

    public async Task<IReadOnlyCollection<PluginRepositoryReleaseDto>> ListReleasesAsync(Guid actorUserId, Guid repositoryId, IHostRuntimeVersion hostRuntime, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsureMayViewIntegrationsAsync(actorUserId, cancellationToken);

        var releases = await db.PluginRepositoryReleases
            .AsNoTracking()
            .Where(r => r.RepositoryId == repositoryId)
            .ToListAsync(cancellationToken);

        var python = await PluginReleasePython.ReadAsync(db, workloads, releases, logger, cancellationToken);
        return PluginReleaseOrdering.OrderBySemverDesc(releases)
            .Select(release => MapReleaseToDto(release, hostRuntime, python.GetValueOrDefault(release.Id)))
            .ToArray();
    }

    public async Task<PluginRepositoryDto> SetSigningKeyAsync(Guid actorUserId, Guid repositoryId, SetPluginRepositorySigningKeyRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Setting or clearing a repository signing key is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        ArgumentNullException.ThrowIfNull(request);

        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken)
            ?? throw new PluginInstallFailedException(PluginRepositoryService.RepositoryNotFoundCode, $"Plugin repository '{repositoryId}' was not found.");

        if (!string.IsNullOrWhiteSpace(request.PublicKeyMlDsa65))
        {
            var validationErrors = PluginManifestSignatureValidator.ValidatePublicKey(request.PublicKeyMlDsa65);
            if (validationErrors.Count > 0)
                throw new ArgumentException($"Invalid public key: {string.Join("; ", validationErrors)}", nameof(request));
        }

        repo.SetSigningKey(request.PublicKeyMlDsa65, request.SignedByIdentifier);
        await db.SaveChangesAsync(cancellationToken);

        var trusted = await trustedKeysSource.ReadAsync(cancellationToken);
        var revalidated = signatureRevalidation is null
            ? default
            : await signatureRevalidation.RevalidateAsync(repo, trusted, cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.repository.signing_key_updated", PluginRepositoryService.PluginRepositoryEntityType, repo.Id, new
            {
                repo.Slug,
                hasKey = !string.IsNullOrWhiteSpace(repo.PublicKeyMlDsa65),
                signedByIdentifier = repo.SignedByIdentifier,
                revalidatedInstances = revalidated.Changed,
            }),
            cancellationToken);

        return MapRepoToDto(repo, trusted);
    }

    private static void ValidateSlug(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug) || !SlugRegex.IsMatch(slug))
            throw new ArgumentException($"Slug '{slug}' is not in the form owner/repo.", nameof(slug));
    }

    private static PluginRepositoryProvider ParseProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return PluginRepositoryProvider.GitHub;
        return Enum.TryParse<PluginRepositoryProvider>(provider, ignoreCase: true, out var p)
            ? p
            : throw new ArgumentException($"Unsupported plugin repository provider '{provider}'.", nameof(provider));
    }

    private void ValidateOciReference(string slug)
    {
        if (!Reeve.Application.Repositories.OciReference.TryParse($"{slug}:latest", out var oci))
            throw new ArgumentException($"'{slug}' is not a valid OCI reference (expected registry-host/repository).", nameof(slug));
        if (!hostPolicy.IsHostAllowed(oci.Host))
            throw new ArgumentException($"OCI registry host '{oci.Host}' is not on the allowlist (Repositories:AllowedHosts).", nameof(slug));
    }

    private void ValidateGitLabSlug(string slug)
    {
        var trimmed = (slug ?? string.Empty).Trim().Trim('/');
        var firstSlash = trimmed.IndexOf('/');
        if (firstSlash <= 0)
            throw new ArgumentException($"GitLab slug '{slug}' must be host/group/project.", nameof(slug));
        var host = trimmed[..firstSlash];
        var projectPath = trimmed[(firstSlash + 1)..];
        if (!host.Contains('.') || !projectPath.Contains('/'))
            throw new ArgumentException($"GitLab slug '{slug}' must be host/group/project.", nameof(slug));
        if (!hostPolicy.IsHostAllowed(host))
            throw new ArgumentException($"GitLab host '{host}' is not on the allowlist (Repositories:AllowedHosts).", nameof(slug));
    }

    private static PluginRepositoryDto ShownTo(IntegrationAccess access, PluginRepositoryDto repository) =>
        access == IntegrationAccess.Manage ? repository : repository with { LastSyncError = WithheldText.Of(repository.LastSyncError) };

    private static PluginRepositoryDto MapRepoToDto(
        PluginRepository repo, TrustedKeysConfig trusted) =>
        new(repo.Id, repo.Slug, repo.DisplayName, repo.Description, repo.IsEnabled,
            repo.Provider.ToString(), repo.LastSyncedAtUtc, repo.LastSyncError,
            repo.CreatedByUserId, repo.CreatedAtUtc,
            repo.PublicKeyMlDsa65, repo.SignedByIdentifier, repo.CredentialId, repo.OwnerIndexId,
            repo.ProposedPublicKeyMlDsa65, repo.ProposedSignedByIdentifier,
            repo.ProposedByIndexId, repo.ProposedAtUtc,
            repo.SigningKeyState.ToString(),
            PluginSigningKeyFingerprint.Compute(repo.PublicKeyMlDsa65),
            PluginSigningKeyFingerprint.Compute(repo.ProposedPublicKeyMlDsa65),
            repo.ProposedPublicKeyMlDsa65 is not null
                && trusted.Trusted.Any(k => string.Equals(k.PublicKeyMlDsa65, repo.ProposedPublicKeyMlDsa65, StringComparison.Ordinal)),
            trusted.Trusted.Count);

    private static PluginRepositoryReleaseDto MapReleaseToDto(
        PluginRepositoryRelease r, IHostRuntimeVersion hostRuntime, PluginReleasePythonDto? python) =>
        new(r.Id, r.RepositoryId, r.Version, r.ReleasedAtUtc, r.ManifestJson,
            r.AssetDownloadUrl, r.Sha256, r.IsYanked, r.CreatedAtUtc,
            PluginReleaseManifest.PlatformRefusal(r.ManifestJson, hostRuntime),
            python);
}
