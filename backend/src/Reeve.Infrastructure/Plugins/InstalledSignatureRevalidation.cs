using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools.Files;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class InstalledSignatureRevalidation(
    ReeveDbContext db,
    IPluginBuilds builds,
    IHostRuntimeVersion hostRuntime,
    ILogger<InstalledSignatureRevalidation> logger) : IInstalledSignatureRevalidator
{
    public async Task<RevalidatedSignatures> RevalidateAsync(TrustedKeysConfig trusted, CancellationToken cancellationToken)
    {
        var total = new RevalidatedSignatures(0, 0);
        foreach (var repository in await db.PluginRepositories.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            var revalidated = await RevalidateAsync(repository, trusted, cancellationToken).ConfigureAwait(false);
            total = new RevalidatedSignatures(total.Changed + revalidated.Changed, total.Unopened + revalidated.Unopened);
        }

        return total;
    }

    public async Task<RevalidatedSignatures> RevalidateAsync(
        PluginRepository repository, TrustedKeysConfig trusted, CancellationToken cancellationToken)
    {
        var candidates = PluginSigningKeyResolver.ResolveForRepository(repository, trusted);
        var installations = await db.PluginInstallations.AsNoTracking()
            .Where(installation => installation.RepositoryId == repository.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var (changed, unopened) = (0, 0);
        foreach (var installation in installations)
        {
            try
            {
                if (await JudgeAsync(installation, candidates, cancellationToken).ConfigureAwait(false) is { } verdict
                    && await RecordAsync(installation, verdict, cancellationToken).ConfigureAwait(false))
                {
                    changed++;
                }
            }
            catch (PluginFilesUnreadableException exception)
            {
                unopened++;
                LogKept(logger, installation.PluginTypeId, installation.InstalledVersion, exception.Message);
            }
            catch (PluginInstallFailedException exception)
            {
                LogKept(logger, installation.PluginTypeId, installation.InstalledVersion, exception.Message);
            }
        }

        return new RevalidatedSignatures(changed, unopened);
    }

    private async Task<SignatureVerificationResult?> JudgeAsync(
        PluginInstallation installation, IReadOnlyList<SigningKeyCandidate> candidates, CancellationToken cancellationToken)
    {
        if (PluginBuildRef.OfManifest(
                installation.PluginTypeId, installation.ArtifactSha256, installation.RepositoryId, installation.InstalledVersion,
                installation.ArtifactManifestJson, hostRuntime) is not { } reference)
        {
            LogKept(logger, installation.PluginTypeId, installation.InstalledVersion, "Its installation record names no build this host can run.");
            return null;
        }

        var manifest = PluginReleaseManifest.ParseManifest(installation.ArtifactManifestJson!);
        var build = await builds.OpenAsync(reference, cancellationToken).ConfigureAwait(false);
        return PluginBuildVerifier.Revalidate(
            installation.ArtifactManifestJson!, build.Directory, manifest.DllAssetName!, manifest.SignedBy, candidates);
    }

    private async Task<bool> RecordAsync(
        PluginInstallation judged, SignatureVerificationResult verdict, CancellationToken cancellationToken)
    {
        if (await db.PluginInstallations
                .SingleOrDefaultAsync(row => row.Id == judged.Id && row.ArtifactSha256 == judged.ArtifactSha256, cancellationToken)
                .ConfigureAwait(false) is not { } installation
            || (verdict.Status == installation.SignatureStatus
                && string.Equals(installation.VerifyingPublicKeyMlDsa65, verdict.VerifyingPublicKeyMlDsa65, StringComparison.Ordinal)))
        {
            return false;
        }

        installation.SetSignature(verdict.Status, verdict.VerifyingPublicKeyMlDsa65);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The signature of the plugin '{PluginTypeId}' {Version} was not checked again; its recorded verdict stays. {Reason}")]
    private static partial void LogKept(ILogger logger, string pluginTypeId, string version, string reason);
}
