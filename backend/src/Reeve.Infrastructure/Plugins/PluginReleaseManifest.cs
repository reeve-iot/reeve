using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Python;

namespace Reeve.Infrastructure.Plugins;

internal sealed record ManifestDocument(
    string PluginTypeId,
    string Version,
    string DisplayName,
    string? DllAssetName,
    string Sha256,
    IReadOnlyList<string> Capabilities,
    Reeve.PluginPackaging.SemVer? SdkFloor,
    string? Signature,
    string? SignedBy,
    Reeve.PluginAbstractions.PluginManifestPermissions Permissions,
    Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? Deployment = null,

    bool PluginTypeIdWasPadded = false,

    IReadOnlyList<Reeve.PluginPackaging.PluginBuildDeclaration>? Builds = null,

    Reeve.PluginPackaging.Declarations.PluginDeclaration? Declared = null,

    string? DeclaredProblem = null,

    string? Executable = null,

    Reeve.PluginPackaging.PythonRequirement? Python = null)
{
    public bool IsExecutable => Executable is not null;

    public string? EntryAssetName => Executable ?? DllAssetName;

    public PythonPlugin? PythonPlugin => Python is null ? null : new PythonPlugin(PluginTypeId, Version, Python);
}

internal static partial class PluginReleaseManifest
{
    [GeneratedRegex(@"^[A-Za-z0-9._-]+\.dll$")]
    internal static partial Regex DllAssetNameRegex { get; }

    private static readonly HashSet<string> ReservedRouteSegments =
        new(StringComparer.OrdinalIgnoreCase) { "types", "instances", "repositories", "marketplace", "config-flow", "oauth", "diagnostics", Persistence.SeedData.SeedIds.SystemPluginTypeId };

    internal static bool IsReservedPluginTypeId(string? pluginTypeId) =>
        pluginTypeId is not null && ReservedRouteSegments.Contains(pluginTypeId.Trim());

    internal static string DescribeEntryRefusal(
        Reeve.Application.Versioning.PluginEntry.Refused refusal, Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime) => refusal.Code switch
    {
        Reeve.Application.Versioning.PluginEntryRefusal.TargetFrameworkUnsupported =>
            $"Plugin requires .NET {refusal.RequiredRuntimeMajor}; this host runs on .NET {hostRuntime.Major}. Upgrade the backend before installing this version.",
        Reeve.Application.Versioning.PluginEntryRefusal.RuntimeIdentifierUnsupported => refusal.PlatformMessage!,
        Reeve.Application.Versioning.PluginEntryRefusal.SdkIncompatible => refusal.Verdict?.Message ?? "The plugin declares an SDK floor this host cannot judge.",
        Reeve.Application.Versioning.PluginEntryRefusal.SignatureRetired => Reeve.Application.Versioning.PluginManifestEra.SignatureRetiredMessage,
        _ => "The plugin manifest cannot be resolved.",
    };

    internal static (string Reason, string Detail, bool UpgradeHostCures)? HostRefusal(
        string manifestJson, string pluginTypeId, string version,
        Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime, bool unattended)
    {
        var judgedBy = unattended && hostRuntime.WarnOnFloor
            ? new Reeve.Application.Versioning.HostRuntimeVersion(hostRuntime.Major, hostRuntime.HostVersion) { SdkVersion = hostRuntime.SdkVersion, RuntimeIdentifier = hostRuntime.RuntimeIdentifier }
            : hostRuntime;
        var entry = Reeve.Application.Versioning.PluginEntryResolver.ResolveManifest(manifestJson, judgedBy).Entry;
        return entry is Reeve.Application.Versioning.PluginEntry.Refused refusal
            && (refusal.Code is Reeve.Application.Versioning.PluginEntryRefusal.SdkIncompatible
                    or Reeve.Application.Versioning.PluginEntryRefusal.RuntimeIdentifierUnsupported
                || refusal.UpgradeHostCures)
                ? (refusal.Reason, $"Plugin '{pluginTypeId}' v{version}: {DescribeEntryRefusal(refusal, hostRuntime)}", refusal.UpgradeHostCures)
                : null;
    }

    internal static (IReadOnlyList<string> Codes, IReadOnlyList<string> DeviceTypes, IReadOnlyList<string> Hosts) DeriveEffectiveGrant(
        PluginManifestPermissions requestedCodesAndTypes,
        IReadOnlyList<string>? userGrantedCodes,
        IReadOnlyList<string>? userGrantedDeviceTypes,
        IReadOnlyList<string>? userGrantedHosts = null)
    {
        var requestedCodes = new HashSet<string>(requestedCodesAndTypes.Codes, StringComparer.Ordinal);
        var desiredCodes = userGrantedCodes ?? requestedCodesAndTypes.Codes;
        var codes = desiredCodes
            .Where(requestedCodes.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var requestedTypeNames = PluginDeviceTypeScope.FromNames(requestedCodesAndTypes.DeviceTypeNames).ToNames();
        var requestedTypeSet = new HashSet<string>(requestedTypeNames, StringComparer.Ordinal);
        var desiredTypes = userGrantedDeviceTypes ?? requestedCodesAndTypes.DeviceTypeNames;
        var canonicalDesired = PluginDeviceTypeScope.FromNames(desiredTypes).ToNames();
        var types = requestedTypeSet.Count == 0
            ? canonicalDesired.Distinct(StringComparer.Ordinal).ToList()
            : canonicalDesired.Where(requestedTypeSet.Contains).Distinct(StringComparer.Ordinal).ToList();

        var desiredHosts = userGrantedHosts ?? requestedCodesAndTypes.Hosts;
        var clampedScope = PluginHostScope.Clamp(desiredHosts.ToArray(), requestedCodesAndTypes.Hosts.ToArray());
        var hosts = clampedScope.AllowAnyHost
            ? new List<string> { PluginHostScope.AnyHostToken }
            : clampedScope.Tokens.ToList();

        return (codes, types, hosts);
    }

    internal static IReadOnlyList<string> MissingRequiredCodes(
        Reeve.PluginAbstractions.PluginManifestPermissions requested,
        IReadOnlyList<string> effectiveCodes)
    {
        var granted = new HashSet<string>(effectiveCodes, StringComparer.Ordinal);
        return requested.RequiredCodes
            .Distinct(StringComparer.Ordinal)
            .Where(c => !granted.Contains(c))
            .ToList();
    }

    internal static string? PlatformRefusal(string? manifestJson, Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime) =>
        (Reeve.Application.Versioning.PluginEntryResolver.ResolveManifest(manifestJson, hostRuntime).Entry
            as Reeve.Application.Versioning.PluginEntry.Refused)?.PlatformMessage;

    internal static List<string>? BuildEntries(ManifestDocument manifest) =>
        manifest.Builds?.Select(build => $"{build.Target}/{manifest.EntryAssetName}").ToList();

    internal static string AnomalyDigest(ManifestDocument manifest, string layerDigest) =>
        manifest.Builds is null
            ? manifest.Sha256
            : PluginArtifactStore.TryNormalizeDigest(layerDigest, out var normalized) ? normalized : layerDigest;

    internal static void RefuseBuildsOutsideOci(ManifestDocument manifest, PluginRepositoryProvider provider)
    {
        if (manifest.Builds is not null && provider != PluginRepositoryProvider.Oci)
            throw new PluginInstallFailedException("invalid_build", manifest.IsExecutable
                ? $"A {provider} release downloads one file and cannot carry the builds of an executable. Publish the plugin to an OCI registry."
                : $"A {provider} release downloads one DLL and cannot declare 'builds'.");
    }

    internal static void RefuseDeclarationProblem(ManifestDocument manifest)
    {
        if (manifest.DeclaredProblem is { } problem)
            throw new PluginInstallFailedException(Reeve.PluginPackaging.PluginManifestReasons.InvalidDeclaration, problem);
        if (manifest.Declared is null)
            throw new PluginInstallFailedException(
                Reeve.PluginPackaging.PluginManifestReasons.DeclarationMissing,
                Reeve.PluginPackaging.PluginManifestReasons.DeclarationMissingProblem(manifest.PluginTypeId, manifest.Version));
    }

    internal static bool IsUndeclaredNative(string manifestJson)
    {
        try
        {
            return ParseManifest(manifestJson).Declared is null;
        }
        catch (PluginInstallFailedException)
        {
            return false;
        }
    }

    internal static ManifestDocument ParseManifest(string json, ILogger? logger = null)
    {
        RefuseSignatureRetired(json);
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment = null;
        Reeve.PluginPackaging.PluginManifestDocument document;
        try { document = Reeve.PluginPackaging.PluginManifestReader.Read(json, section => Reeve.PluginDeployment.PluginDeploymentRule.Refuse(section, out deployment)); }
        catch (Reeve.PluginPackaging.PluginManifestException ex)
        {
            throw new PluginInstallFailedException(ex.Reason, ex.Message, ex.InnerException);
        }

        return new ManifestDocument(
            document.PluginTypeId,
            document.Version,
            document.DisplayName,
            document.DllAssetName,
            document.Sha256,
            document.Capabilities,
            document.SdkFloor,
            document.Signature,
            document.SignedBy,
            document.Permissions,
            deployment,
            document.PluginTypeIdWasPadded,
            document.Builds,
            document.Declared,
            document.DeclaredProblem,
            document.Executable,
            document.Python);
    }

    internal static ManifestDocument? TryParseManifest(string? json, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return ParseManifest(json, logger);
        }
        catch (PluginInstallFailedException)
        {
            return null;
        }
    }

    internal static async Task<ManifestDocument?> OfInstalledAsync(
        ReeveDbContext db, PluginInstallation? installation, ILogger logger, CancellationToken cancellationToken)
    {
        if (installation is null) return null;
        if (TryParseManifest(installation.ArtifactManifestJson, logger) is { } snapshot) return snapshot;
        var release = await db.PluginRepositoryReleases.AsNoTracking()
            .FirstOrDefaultAsync(r => r.RepositoryId == installation.RepositoryId
                && r.Version == installation.InstalledVersion, cancellationToken);
        return TryParseManifest(release?.ManifestJson, logger);
    }

    internal static void RefuseSignatureRetired(string? manifestJson)
    {
        if (Reeve.Application.Versioning.PluginManifestEra.IsSignedUnderRetiredAlgorithm(manifestJson))
            throw new PluginInstallFailedException(
                Reeve.Application.Versioning.PluginManifestEra.SignatureRetiredCode,
                Reeve.Application.Versioning.PluginManifestEra.SignatureRetiredMessage);
    }
}
