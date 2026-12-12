using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class InstalledPluginFiles(
    ILogger<InstalledPluginFiles> logger,
    IServiceScopeFactory scopeFactory,
    IOptions<PluginsOptions> pluginsOptions,
    IHostRuntimeVersion hostRuntime,
    ITrustedKeysSource trustedKeysSource)
{
    private readonly PluginsOptions _options = pluginsOptions.Value;

    internal void WarnWhenFloorUnmet(string pluginTypeId, Reeve.Application.Versioning.PluginEntry.Resolved entry)
    {
        if (entry.UnmetFloor is not { } floor)
            return;
        logger.LogWarning(
            "Plugin '{PluginTypeId}' loads build {Framework} although it asks for SDK >= {Floor} and this host provides SDK {HostSdk} (compatibility is set to warn).",
            pluginTypeId, entry.Build?.TargetFramework, floor, hostRuntime.SdkVersion);
        AuditLoadFireAndForget("plugin.compatibility.warned", pluginTypeId, new
        {
            pluginTypeId,
            reason = $"requires SDK >= {floor}; running host provides {hostRuntime.SdkVersion}",
            targetFramework = entry.Build?.TargetFramework,
        });
    }

    internal void AuditLoadFireAndForget(string action, string pluginTypeId, object metadata) =>
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
                await writer.WriteAsync(new AppAuditEntry(
                    ActorUserId: null, Action: action, EntityType: "PluginType", Metadata: metadata));
            }
            catch (Exception ex)
            {
                LogInstallAuditWriteFailed(logger, ex, action, pluginTypeId);
            }
        });

    internal sealed record DllSigningInfo(
        Guid InstallationId,
        SignatureStatus StoredStatus,
        string? ManifestSignature,
        string? ManifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> Candidates)
    {
        public string ManifestJson { get; init; } = "";

        public string? TargetFramework { get; init; }

        public SemVer? SdkFloor { get; init; }
    }

    internal static PluginRepositoryRelease? PickReleaseForInstalledVersion(
        IEnumerable<PluginRepositoryRelease> candidates,
        string? installedVersion)
    {
        var list = candidates as IList<PluginRepositoryRelease> ?? candidates.ToList();
        if (!string.IsNullOrWhiteSpace(installedVersion))
        {
            var exact = list.FirstOrDefault(
                r => string.Equals(r.Version, installedVersion, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
            {
                return exact;
            }
        }
        return PluginReleaseOrdering.PickLatest(list);
    }

    internal static InstalledPluginManifest? PickInstalledManifest(
        IEnumerable<InstalledPluginManifest> candidates,
        string? installedVersion,
        Guid? installationId = null)
    {
        var list = candidates as IList<InstalledPluginManifest> ?? candidates.ToList();
        if (list.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(installedVersion))
        {
            var byDirectory = list
                .Where(m => string.Equals(
                    Path.GetFileName(m.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                    installedVersion,
                    StringComparison.Ordinal))
                .OrderBy(m => InstallationRank(m.DirectoryPath, installationId))
                .FirstOrDefault();
            if (byDirectory != null)
                return byDirectory;

            var byManifest = list
                .Where(m => string.Equals(m.Version, installedVersion, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => InstallationRank(m.DirectoryPath, installationId))
                .FirstOrDefault();
            if (byManifest != null)
                return byManifest;

            return null;
        }

        var highest = list[0];
        for (var i = 1; i < list.Count; i++)
        {
            if (CompareInstalledVersions(list[i].Version, highest.Version) > 0)
                highest = list[i];
        }
        return highest;
    }

    internal readonly record struct InstalledPin(string Version, Guid InstallationId);

    internal static int InstallationRank(string versionDirectory, Guid? installationId)
    {
        var parent = Path.GetDirectoryName(versionDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return installationId is { } id
            && string.Equals(Path.GetFileName(parent), id.ToString("D"), StringComparison.OrdinalIgnoreCase)
                ? 0
                : 1;
    }

    internal static string DirectoryVersionOf(InstalledPluginManifest m)
    {
        var leaf = Path.GetFileName(
            m.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(leaf) ? (m.Version ?? "?") : leaf;
    }

    internal static int CompareInstalledVersions(string? a, string? b)
    {
        var okA = SemVer.TryParse(a, out var pa);
        var okB = SemVer.TryParse(b, out var pb);
        if (okA && okB) return pa.CompareTo(pb);
        if (okA) return 1;
        if (okB) return -1;
        return string.CompareOrdinal(a ?? string.Empty, b ?? string.Empty);
    }

    internal Dictionary<string, InstalledPin> ReadInstalledPinsByTypeId()
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            return LoadInstalledPinsByTypeId(scope.ServiceProvider.GetRequiredService<ReeveDbContext>());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not read 'plugin_installations'; the boot stops rather than guess which version of each plugin was installed.");
            throw;
        }
    }

    internal static string? PinOf(Dictionary<string, string> installedVersionByTypeId, string pluginTypeId) =>
        installedVersionByTypeId.TryGetValue(pluginTypeId, out var pinned) && !string.IsNullOrWhiteSpace(pinned)
            ? pinned
            : null;

    internal static List<string> ExistingRoots(IReadOnlyList<string> pluginRoots) => pluginRoots
        .Where(root => !string.IsNullOrWhiteSpace(root))
        .Select(Path.GetFullPath)
        .Distinct(StringComparer.Ordinal)
        .Where(Directory.Exists)
        .ToList();

    internal static Dictionary<string, string> LoadInstalledVersionsByTypeId(ReeveDbContext db)
        => PickedInstallations(db).ToDictionary(i => i.PluginTypeId.Trim(), i => i.InstalledVersion, StringComparer.OrdinalIgnoreCase);

    internal static Dictionary<string, InstalledPin> LoadInstalledPinsByTypeId(ReeveDbContext db)
        => PickedInstallations(db).ToDictionary(
            i => i.PluginTypeId.Trim(), i => new InstalledPin(i.InstalledVersion, i.RepositoryId), StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<PluginInstallation> PickedInstallations(ReeveDbContext db)
        => db.PluginInstallations
            .AsNoTracking()
            .ToList()
            .GroupBy(i => i.PluginTypeId?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(group => PluginInstallationPrecedence.Pick(group, group.Key))
            .OfType<PluginInstallation>();

    internal static string SigningKeyOf(bool manifestOnDisk, Reeve.Application.Versioning.PluginEntry.Resolved entry) =>
        manifestOnDisk
            ? Path.GetFullPath(entry.EntryPath)
            : Path.GetFileName(entry.EntryPath).ToLowerInvariant();

    internal Dictionary<string, DllSigningInfo> LoadSigningInfo(
        string pluginDirectory,
        IReadOnlyDictionary<string, Reeve.Application.Versioning.PluginEntryResolution>? entryResolutions = null)
    {
        var result = new Dictionary<string, DllSigningInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var trusted = trustedKeysSource.ReadAsync().GetAwaiter().GetResult();

            var installations = db.PluginInstallations
                .AsNoTracking()
                .ToList()
                .GroupBy(i => i.PluginTypeId?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(group => PluginInstallationPrecedence.Pick(group, group.Key))
                .OfType<PluginInstallation>()
                .ToList();
            var diskManifests = InstalledPluginManifest.ScanInstallRoot(pluginDirectory);
            var repositories = db.PluginRepositories.AsNoTracking().ToList().ToDictionary(r => r.Id);
            var repoReleases = installations.Any(i => string.IsNullOrWhiteSpace(i.ArtifactManifestJson))
                ? db.PluginRepositoryReleases.AsNoTracking().ToList()
                : [];

            foreach (var installation in installations)
            {
                try
                {
                    AddSigningInfo(result, installation, repoReleases, diskManifests, repositories, trusted, entryResolutions);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not build the signing information of '{PluginTypeId}'.", installation.PluginTypeId);
                }
            }
        }
        catch (InvalidOperationException ex) when (!DatabaseContention.IsDatabaseFault(ex))
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load plugin signing information; under RequireSignature every installed type's DLL is refused.");
        }

        return result;
    }

    private void AddSigningInfo(
        Dictionary<string, DllSigningInfo> result,
        PluginInstallation installation,
        List<PluginRepositoryRelease> repoReleases,
        IReadOnlyList<InstalledPluginManifest> diskManifests,
        Dictionary<Guid, PluginRepository> repositories,
        TrustedKeysConfig trusted,
        IReadOnlyDictionary<string, Reeve.Application.Versioning.PluginEntryResolution>? entryResolutions)
    {
        var typeId = installation.PluginTypeId.Trim();
        var release = string.IsNullOrWhiteSpace(installation.ArtifactManifestJson)
            ? PickReleaseForInstalledVersion(
                repoReleases.Where(r => ManifestDeclaresPluginType(r.ManifestJson, typeId)), installation.InstalledVersion)
            : null;
        var manifestJson = string.IsNullOrWhiteSpace(installation.ArtifactManifestJson)
            ? release?.ManifestJson
            : installation.ArtifactManifestJson;
        if (manifestJson is null)
            return;

        var installedManifest = PickInstalledManifest(
            diskManifests.Where(m => m.PluginTypeId.Equals(typeId, StringComparison.OrdinalIgnoreCase)),
            installation.InstalledVersion, installation.RepositoryId);
        var entry = installedManifest is null
            ? Reeve.Application.Versioning.PluginEntryResolver.ResolveManifest(manifestJson, hostRuntime).Entry
            : (entryResolutions is not null
                && entryResolutions.TryGetValue(Path.GetFullPath(installedManifest.DirectoryPath), out var cached)
                    ? cached
                    : installedManifest.ResolveEntry(hostRuntime)).Entry;
        if (entry is not Reeve.Application.Versioning.PluginEntry.Resolved selectedEntry)
            return;

        var repository = repositories.GetValueOrDefault(installation.RepositoryId);
        if (SigningInfoOf(installation, manifestJson, repository, trusted, selectedEntry) is { } info)
            result[SigningKeyOf(installedManifest is not null, selectedEntry)] = info;
    }

    internal static DllSigningInfo? SigningInfoOf(
        PluginInstallation installation,
        string? manifestJson,
        PluginRepository? repository,
        TrustedKeysConfig trusted,
        Reeve.Application.Versioning.PluginEntry.Resolved selected)
    {
        if (string.IsNullOrWhiteSpace(manifestJson))
            return null;

        using var doc = System.Text.Json.JsonDocument.Parse(manifestJson);
        string? signedBy = doc.RootElement.TryGetProperty("signedBy", out var sb) && sb.ValueKind == System.Text.Json.JsonValueKind.String
            ? sb.GetString()
            : null;
        var candidates = SigningCandidatesOf(installation, repository, trusted);

        return new DllSigningInfo(
            installation.Id, installation.SignatureStatus, SignatureOfSelectedBuild(manifestJson, selected), signedBy, candidates)
        {
            ManifestJson = manifestJson,
            TargetFramework = selected.Build?.TargetFramework,
            SdkFloor = selected.Build?.SdkFloor,
        };
    }

    /// <summary>
    /// The keys an installed artefact may verify under, native or WASM alike: the repository's pin and the operator's
    /// trusted keys, minus the revoked ones, and for a sideloaded install with no repository the key it verified under at
    /// install unless that key has since been revoked. Never a key the artefact's own manifest names.
    /// </summary>
    internal static List<SigningKeyCandidate> SigningCandidatesOf(
        PluginInstallation installation, PluginRepository? repository, TrustedKeysConfig trusted)
    {
        var candidates = PluginSigningKeyResolver.Resolve(repository?.PublicKeyMlDsa65, repository?.SignedByIdentifier, trusted).ToList();
        if (repository is null
            && installation.VerifyingPublicKeyMlDsa65?.Trim() is { Length: > 0 } storedRaw
            && PluginManifestSignatureValidator.CanonicalPublicKey(storedRaw) is var stored
            && !trusted.Revoked.Contains(stored)
            && candidates.TrueForAll(c => c.PublicKeyMlDsa65 != stored))
        {
            candidates.Insert(0, new SigningKeyCandidate(stored, null));
        }

        return candidates;
    }

    internal static string? SignatureOfSelectedBuild(string releaseManifestJson, Reeve.Application.Versioning.PluginEntry.Resolved selected)
    {
        var reading = Reeve.PluginPackaging.PluginBuildsReader.Read(releaseManifestJson);
        return reading.IsList
            ? reading.Builds.FirstOrDefault(build => string.Equals(build.TargetFramework, selected.Build?.TargetFramework, StringComparison.Ordinal))?.Signature
            : Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(releaseManifestJson).Signature;
    }

    internal Dictionary<string, string>? InstalledVersionsOrNull(string pluginTypeId)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            return LoadInstalledVersionsByTypeId(db);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the installation record of '{PluginTypeId}'.", pluginTypeId);
            return null;
        }
    }

    private static bool ManifestDeclaresPluginType(string manifestJson, string pluginTypeId)
    {
        if (string.IsNullOrWhiteSpace(manifestJson) || string.IsNullOrWhiteSpace(pluginTypeId))
        {
            return false;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(manifestJson);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("pluginTypeId", out var id)
                   && id.ValueKind == System.Text.Json.JsonValueKind.String
                   && string.Equals(id.GetString(), pluginTypeId, StringComparison.OrdinalIgnoreCase);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    internal bool VerifyAssemblySignature(
        string assemblyPath, Dictionary<string, DllSigningInfo> signingInfoByDllName, string? installedOwnerTypeId,
        out string? rejectReason)
    {
        rejectReason = null;
        var dllName = Path.GetFileName(assemblyPath).ToLowerInvariant();
        if (!signingInfoByDllName.TryGetValue(Path.GetFullPath(assemblyPath), out var info)
            && !signingInfoByDllName.TryGetValue(dllName, out info))
        {
            if (installedOwnerTypeId is not null && _options.RequireSignature)
            {
                rejectReason = PluginSignatureVerifier.SigningInfoMissing;
                logger.LogWarning(
                    "Refusing to load '{Assembly}' — its type is installed but no signing information was found for it. RequireSignature=true.",
                    assemblyPath);
                AuditLoadFireAndForget(
                    "plugin.signature.rejected", installedOwnerTypeId, new { pluginTypeId = installedOwnerTypeId, dllName, reason = rejectReason });
                return false;
            }

            return true;
        }

        var result = PluginSignatureVerifier.VerifyBuild(
            assemblyPath,
            info.ManifestJson,
            info.TargetFramework,
            info.ManifestSignature,
            info.ManifestSignedBy,
            info.Candidates);

        var statusChanged = result.Status != info.StoredStatus;
        if (statusChanged)
        {
            PersistSignatureStatusFireAndForget(info.InstallationId, result.Status, result.VerifyingPublicKeyMlDsa65);
        }

        if (_options.RequireSignature && result.Status != SignatureStatus.Verified)
        {
            var reason = result.Reason ?? "signature_invalid";
            rejectReason = reason;
            logger.LogWarning(
                "Refusing to load '{Assembly}' — signature verification failed ({Reason}). RequireSignature=true.",
                assemblyPath, reason);

            AuditSignatureRejectedFireAndForget(info.InstallationId, dllName, reason);

            return false;
        }

        if (result.Status == SignatureStatus.Verified
            && PluginFloorBound.Judge(info.SdkFloor, assemblyPath) is { IsCompatible: false } belowBuild)
        {
            rejectReason = belowBuild.ReasonCode;
            logger.LogWarning("Refusing to load '{Assembly}': {Reason}", assemblyPath, belowBuild.Message);
            AuditLoadFireAndForget(
                "plugin.load.rejected", installedOwnerTypeId ?? dllName,
                new { pluginTypeId = installedOwnerTypeId, dllName, reason = belowBuild.ReasonCode, detail = belowBuild.Message });
            return false;
        }

        if (result.Status == SignatureStatus.Verified)
        {
            LogDllSignatureVerified(logger, assemblyPath);
        }

        if (statusChanged)
        {
            var action = result.Status switch
            {
                SignatureStatus.Verified => "plugin.signature.verified",
                SignatureStatus.Unsigned => "plugin.signature.unsigned",
                _ => "plugin.signature.rejected",
            };
            AuditSignatureChangeFireAndForget(
                info.InstallationId, action, dllName, info.StoredStatus.ToString(), result.Status.ToString(), result.Reason);
        }

        return true;
    }

    private void PersistSignatureStatusFireAndForget(Guid installationId, SignatureStatus newStatus, string? pubKey) =>
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                var installation = await db.PluginInstallations.FindAsync(installationId);
                if (installation != null)
                {
                    installation.SetSignature(newStatus, pubKey);
                    await db.SaveChangesAsync();
                }
            }
            catch (Exception ex)
            {
                LogFailedPersistUpdatedSignatureStatus(logger, ex, installationId);
            }
        });

    private void AuditSignatureRejectedFireAndForget(Guid installationId, string dllName, string reason) =>
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
                await writer.WriteAsync(new AppAuditEntry(
                    ActorUserId: null,
                    Action: "plugin.signature.rejected",
                    EntityType: "PluginInstallation",
                    EntityId: installationId,
                    Metadata: new { dllName, reason }));
            }
            catch (Exception ex)
            {
                LogSignatureRejectedAuditWriteFailed(logger, ex, dllName);
            }
        });

    private void AuditSignatureChangeFireAndForget(
        Guid installationId, string action, string dllName, string previousStatus, string status, string? reason) =>
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
                await writer.WriteAsync(new AppAuditEntry(
                    ActorUserId: null,
                    Action: action,
                    EntityType: "PluginInstallation",
                    EntityId: installationId,
                    Metadata: new { dllName, previousStatus, status, reason }));
            }
            catch (Exception ex)
            {
                LogSignatureAuditWriteFailed(logger, ex, action, dllName);
            }
        });

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to write the {Action} audit entry for {PluginTypeId}.")]
    private static partial void LogInstallAuditWriteFailed(ILogger logger, Exception exception, string action, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to persist updated signature status for installation {InstallationId} (best-effort, non-fatal).")]
    private static partial void LogFailedPersistUpdatedSignatureStatus(ILogger logger, Exception exception, Guid installationId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to write plugin.signature.rejected audit entry for {DllName} (best-effort, non-fatal).")]
    private static partial void LogSignatureRejectedAuditWriteFailed(ILogger logger, Exception exception, string dllName);

    [LoggerMessage(Level = LogLevel.Information, Message = "DLL '{Assembly}' signature verified.")]
    private static partial void LogDllSignatureVerified(ILogger logger, string assembly);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to write {Action} audit entry for {DllName} (best-effort, non-fatal).")]
    private static partial void LogSignatureAuditWriteFailed(ILogger logger, Exception exception, string action, string dllName);
}
