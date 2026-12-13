using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.PluginPackaging.Hosts;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginArtifactStaging(
    ITrustedKeysSource trustedKeysSource,
    IAuditWriter auditWriter,
    Reeve.Application.Repositories.IRepositoryCredentialStore credentialStore,
    IWasmHotInstaller wasmHotInstaller,
    Pools.Pooled.PooledPartsDescriber partsDescriber,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    PluginsOptions options,
    PluginArtifactDownloader downloader,
    PluginUpdateSnapshots snapshots)
{
    public async Task<StagedPluginArtifact> StageAsync(
        PluginInstallAttempt attempt, PluginLayerStaging layerStaging, CancellationToken cancellationToken)
    {
        var release = attempt.Release;
        var stagedPath = attempt.IsList ? layerStaging.Directory : Path.Combine(layerStaging.Directory, Path.GetFileName(attempt.TargetPath));
        var ociLayerBlob = await DownloadAsync(attempt, layerStaging, stagedPath, cancellationToken);

        var signingCandidates = PluginSigningKeyResolver.ResolveForRepository(attempt.Repo, await trustedKeysSource.ReadAsync(cancellationToken));
        var verified = await VerifyAsync(attempt, layerStaging, stagedPath, signingCandidates, cancellationToken);
        var inspectedPath = await ResolveInspectedEntryAsync(attempt, layerStaging, stagedPath, cancellationToken);
        var signature = await JudgeSignatureAsync(attempt, verified, stagedPath, signingCandidates, cancellationToken);

        PluginOperationAbandonedException.ThrowIfLost("writing its manifest and configuration", attempt.InstallLockLost);

        await File.WriteAllTextAsync(
            Path.Combine(layerStaging.Directory, InstalledPluginManifest.FileName),
            release.ManifestJson,
            cancellationToken);
        await PluginArtifactDigestMarker.WriteAsync(layerStaging.Directory, release.Sha256, cancellationToken);

        var anomalies = await JudgeAnomaliesAsync(attempt, signature, cancellationToken);
        await RefuseHostFaultsAsync(attempt, layerStaging, stagedPath, inspectedPath, cancellationToken);

        if (anomalies.Count > 0)
        {
            await auditWriter.WriteAsync(
                attempt.ReleaseEntry("plugin.install.confirmed", new
                {
                    attempt.Repo.Slug,
                    release.Version,
                    acknowledged = anomalies.Select(a => a.Code),
                }),
                cancellationToken);
        }

        return new StagedPluginArtifact(stagedPath, ociLayerBlob, signature);
    }

    private async Task<byte[]?> DownloadAsync(
        PluginInstallAttempt attempt, PluginLayerStaging layerStaging, string stagedPath, CancellationToken cancellationToken)
    {
        try
        {
            return attempt.Repo.Provider == PluginRepositoryProvider.Oci
                ? await DownloadOciAsync(attempt, layerStaging, stagedPath, cancellationToken)
                : await DownloadFromProviderAsync(attempt, stagedPath, cancellationToken);
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { attempt.Repo.Slug, attempt.Release.Version, reason = ex.Reason }),
                cancellationToken);
            throw;
        }
    }

    private async Task<byte[]?> DownloadOciAsync(
        PluginInstallAttempt attempt, PluginLayerStaging layerStaging, string stagedPath, CancellationToken cancellationToken)
    {
        var (repo, release) = (attempt.Repo, attempt.Release);
        var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;
        return await downloader.DownloadOciTarAndExtractAsync(
            release.AssetDownloadUrl, release.Sha256, token, layerStaging.Directory, stagedPath,
            PluginReleaseManifest.BuildEntries(attempt.Manifest), cancellationToken);
    }

    private async Task<byte[]?> DownloadFromProviderAsync(
        PluginInstallAttempt attempt, string stagedPath, CancellationToken cancellationToken)
    {
        var (repo, release) = (attempt.Repo, attempt.Release);
        var provider = downloader.ResolveProvider(repo.Provider);
        var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;
        var assetToken = PluginArtifactDownloader.CredentialFor(repo, release.AssetDownloadUrl, token);
        await downloader.DownloadAndVerifyAsync(release.AssetDownloadUrl, stagedPath, release.Sha256, provider, assetToken, cancellationToken);
        return null;
    }

    private async Task<VerifiedBuilds?> VerifyAsync(
        PluginInstallAttempt attempt, PluginLayerStaging layerStaging, string stagedPath,
        IReadOnlyList<SigningKeyCandidate> signingCandidates, CancellationToken cancellationToken)
    {
        try
        {
            return PluginArtifactVerification.VerifyStagedArtifact(
                attempt.Manifest, attempt.Release.ManifestJson, layerStaging.Directory, stagedPath, signingCandidates);
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { attempt.Repo.Slug, attempt.Release.Version, reason = ex.Reason, detail = ex.Message }),
                cancellationToken);
            throw;
        }
    }

    private async Task<string> ResolveInspectedEntryAsync(
        PluginInstallAttempt attempt, PluginLayerStaging layerStaging, string stagedPath, CancellationToken cancellationToken)
    {
        if (attempt.IsWasm)
            return stagedPath;

        var release = attempt.Release;
        var selection = Reeve.Application.Versioning.PluginEntryResolver.Resolve(release.ManifestJson, layerStaging.Directory, hostRuntime).Entry;
        if (selection is Reeve.Application.Versioning.PluginEntry.Resolved selected)
            return selected.EntryPath;

        if (selection is not Reeve.Application.Versioning.PluginEntry.Refused entryRefusal)
            return stagedPath;

        await auditWriter.WriteAsync(
            attempt.Failed(new
            {
                attempt.Repo.Slug, release.Version, reason = entryRefusal.Reason, requiredRuntimeMajor = entryRefusal.RequiredRuntimeMajor,
                requiredSdkVersion = entryRefusal.RequiredSdkVersion?.ToString(),
            }),
            cancellationToken);
        throw new PluginInstallFailedException(entryRefusal.Reason, PluginReleaseManifest.DescribeEntryRefusal(entryRefusal, hostRuntime));
    }

    private async Task<SignatureVerificationResult> JudgeSignatureAsync(
        PluginInstallAttempt attempt, VerifiedBuilds? verified, string stagedPath,
        IReadOnlyList<SigningKeyCandidate> signingCandidates, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        var (sigResult, signatureBlocksInstall) = verified is not null
            ? (verified.Signature, options.RequireSignature && verified.Signature.Status != SignatureStatus.Verified)
            : PluginArtifactVerification.ResolveInstallSignature(
                stagedPath,
                attempt.IsWasm,
                release.ManifestJson,
                Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(release.ManifestJson).Signature,
                manifest.SignedBy,
                signingCandidates,
                options.RequireSignature,
                options.RequireSignatureWasm);

        if (signatureBlocksInstall)
        {
            var reason = sigResult.Reason ?? PluginRepositoryService.SignatureRequiredCode;
            var auditAction = sigResult.Status == SignatureStatus.Unsigned
                ? "plugin.signature.unsigned"
                : "plugin.signature.rejected";

            await auditWriter.WriteAsync(
                attempt.ReleaseEntry(auditAction, new
                {
                    repo.Slug,
                    release.Version,
                    reason,
                }),
                cancellationToken);

            throw new PluginInstallFailedException(PluginRepositoryService.SignatureRequiredCode,
                $"Plugin signature verification failed ({reason}). {(attempt.IsWasm ? "Plugins:RequireSignatureWasm" : "Plugins:RequireSignature")} is enabled.");
        }

        var sigAuditAction = sigResult.Status switch
        {
            SignatureStatus.Verified => "plugin.signature.verified",
            SignatureStatus.Unsigned => "plugin.signature.unsigned",
            _ => "plugin.signature.rejected",
        };

        await auditWriter.WriteAsync(
            attempt.ReleaseEntry(sigAuditAction, new
            {
                repo.Slug,
                release.Version,
                reason = sigResult.Reason,
            }),
            cancellationToken);

        return sigResult;
    }

    private async Task<List<PluginUpdateAnomaly>> JudgeAnomaliesAsync(
        PluginInstallAttempt attempt, SignatureVerificationResult sigResult, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        var candidateSnapshot = new PluginSnapshot(
            manifest.PluginTypeId,
            attempt.EntryAssetName,
            manifest.SignedBy,
            sigResult.Status,
            sigResult.VerifyingPublicKeyMlDsa65,
            manifest.Capabilities,
            manifest.Version,
            PluginReleaseManifest.AnomalyDigest(manifest, release.Sha256),
            manifest.Loader);

        var previousSnapshot = await snapshots.BuildPreviousSnapshotAsync(repo.Id, manifest.PluginTypeId, release.Version, cancellationToken);
        var anomalies = PluginUpdateAnomalyDetector.Detect(previousSnapshot, candidateSnapshot)
            .Concat(await snapshots.SourceChangeAnomaliesAsync(repo.Id, manifest.PluginTypeId, cancellationToken))
            .ToList();
        var acknowledged = new HashSet<string>(attempt.Request.AcknowledgedAnomalies ?? Array.Empty<string>(), StringComparer.Ordinal);
        var unacknowledged = anomalies.Where(a => !acknowledged.Contains(a.Code)).ToList();

        if (unacknowledged.Count > 0)
        {
            await auditWriter.WriteAsync(
                attempt.ReleaseEntry("plugin.update.anomaly_detected", new
                {
                    repo.Slug,
                    release.Version,
                    anomalies = anomalies.Select(a => new { a.Code, a.Severity, a.Previous, a.Candidate }),
                }),
                cancellationToken);
            throw new PluginInstallRequiresConfirmationException(
                anomalies.Select(a => new PluginInstallAnomaly(a.Code, a.Severity, a.Previous, a.Candidate)).ToList());
        }

        return anomalies;
    }

    private async Task RefuseHostFaultsAsync(
        PluginInstallAttempt attempt, PluginLayerStaging layerStaging, string stagedPath, string inspectedPath,
        CancellationToken cancellationToken)
    {
        var manifest = attempt.Manifest;
        IReadOnlyList<PluginConfigHostFault> hostFaults = [];
        if (!attempt.IsWasm)
        {
            hostFaults = await JudgeNativeDeclarationAsync(attempt, inspectedPath, manifest.Declared!, cancellationToken);
        }
        else if (PluginConfigHostToken.AnyIn(manifest.Permissions.Hosts))
        {
            hostFaults = await wasmHotInstaller.ConfigHostFaultsAsync(
                attempt.IsList ? Path.Combine(layerStaging.Directory, attempt.EntryAssetName) : stagedPath,
                manifest.Permissions.Hosts, cancellationToken);
        }

        if (hostFaults.Count == 0)
            return;

        var detail = string.Join("; ", hostFaults.Select(f => f.Message));
        await auditWriter.WriteAsync(
            attempt.Failed(new { attempt.Repo.Slug, attempt.Release.Version, reason = PluginRepositoryService.InvalidManifestCode, faults = hostFaults.Select(f => f.Code.ToString()), detail }),
            cancellationToken);
        throw new PluginInstallFailedException(PluginRepositoryService.InvalidManifestCode, $"Manifest 'hosts': {detail}");
    }

    private async Task<IReadOnlyList<PluginConfigHostFault>> JudgeNativeDeclarationAsync(
        PluginInstallAttempt attempt, string stagedPath, Reeve.PluginPackaging.Declarations.PluginDeclaration declared,
        CancellationToken cancellationToken)
    {
        var manifest = attempt.Manifest;
        var parts = declared.Parts;

        if (declared.Factory is null && parts.Blocks.Count == 0 && parts.Triggers.Count == 0 && parts.AlertSubscribers.Count == 0)
        {
            throw await DeclarationRefusalAsync(
                attempt,
                Catalogue.NativePluginRefusals.NothingDeclared,
                Catalogue.NativePluginRefusals.NothingDeclaredProblem(manifest.PluginTypeId),
                "no plugin type, block, trigger or alert subscriber",
                cancellationToken);
        }

        var described = partsDescriber.Describe(
            new Pools.Pooled.PooledPartsOwner(manifest.PluginTypeId, stagedPath, manifest.Version, manifest.Permissions, declared));
        if (described.Refused.Count > 0)
        {
            throw await DeclarationRefusalAsync(
                attempt,
                Catalogue.NativePluginRefusals.BlockDeclarationRefused,
                Catalogue.NativePluginRefusals.BlockDeclarationRefusedProblem(manifest.PluginTypeId, manifest.Version, described.RefusedBlocks.Select(block => (block.BlockTypeId, block.Reason))),
                string.Join("; ", described.RefusedBlocks.Select(block => $"{block.BlockTypeId} ({block.Reason})")),
                cancellationToken);
        }

        if (described.RefusedParts.Count > 0)
        {
            throw await DeclarationRefusalAsync(
                attempt,
                Reeve.PluginPackaging.PluginManifestReasons.InvalidDeclaration,
                Catalogue.NativePluginRefusals.PartsRefusedProblem(manifest.PluginTypeId, manifest.Version, described.RefusedParts),
                string.Join("; ", described.RefusedParts),
                cancellationToken);
        }

        return PluginConfigHostToken.AnyIn(manifest.Permissions.Hosts)
            ? PluginConfigHostToken.DeclaredFaults(declared.Factory, manifest.PluginTypeId, manifest.Permissions.Hosts)
            : [];
    }

    private async Task<PluginInstallFailedException> DeclarationRefusalAsync(
        PluginInstallAttempt attempt, string reason, string problem, string detail, CancellationToken cancellationToken)
    {
        await auditWriter.WriteAsync(
            attempt.Failed(new { attempt.Repo.Slug, attempt.Release.Version, reason, detail }),
            cancellationToken);
        return new PluginInstallFailedException(reason, problem);
    }
}
