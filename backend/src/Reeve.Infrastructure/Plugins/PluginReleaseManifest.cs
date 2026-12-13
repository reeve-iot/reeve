using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions;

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
    Reeve.PluginAbstractions.PluginLoaderKind Loader = Reeve.PluginAbstractions.PluginLoaderKind.Native,
    string? ModuleAssetName = null,
    string? AbiVersion = null,
    Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? Deployment = null,

    bool PluginTypeIdWasPadded = false,

    IReadOnlyList<Reeve.PluginPackaging.PluginBuildDeclaration>? Builds = null,

    Reeve.PluginPackaging.Declarations.PluginDeclaration? Declared = null,

    string? DeclaredProblem = null);

internal static partial class PluginReleaseManifest
{
    [GeneratedRegex(@"^[A-Za-z0-9._-]+\.dll$")]
    internal static partial Regex DllAssetNameRegex { get; }

    [GeneratedRegex(@"^[A-Za-z0-9._-]+\.wasm$")]
    internal static partial Regex ModuleAssetNameRegex { get; }

    private static readonly HashSet<string> ReservedRouteSegments =
        new(StringComparer.OrdinalIgnoreCase) { "types", "instances", "repositories", "marketplace", "config-flow", "oauth", "diagnostics", Persistence.SeedData.SeedIds.SystemPluginTypeId };

    internal static bool IsReservedPluginTypeId(string? pluginTypeId) =>
        pluginTypeId is not null && ReservedRouteSegments.Contains(pluginTypeId.Trim());

    internal static string DescribeEntryRefusal(
        Reeve.Application.Versioning.PluginEntry.Refused refusal, Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime) => refusal.Code switch
    {
        Reeve.Application.Versioning.PluginEntryRefusal.TargetFrameworkUnsupported =>
            $"Plugin requires .NET {refusal.RequiredRuntimeMajor}; this host runs on .NET {hostRuntime.Major}. Upgrade the backend before installing this version.",
        Reeve.Application.Versioning.PluginEntryRefusal.SdkIncompatible => refusal.Verdict?.Message ?? "The plugin declares an SDK floor this host cannot judge.",
        Reeve.Application.Versioning.PluginEntryRefusal.SignatureRetired => Reeve.Application.Versioning.PluginManifestEra.SignatureRetiredMessage,
        _ => "The plugin manifest cannot be resolved.",
    };

    internal static (string Reason, string Detail, bool UpgradeHostCures)? HostRefusal(
        string manifestJson, string pluginTypeId, string version,
        Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime, bool unattended)
    {
        var judgedBy = unattended && hostRuntime.WarnOnFloor
            ? new Reeve.Application.Versioning.HostRuntimeVersion(hostRuntime.Major, hostRuntime.HostVersion) { SdkVersion = hostRuntime.SdkVersion }
            : hostRuntime;
        var resolved = Reeve.Application.Versioning.PluginEntryResolver.ResolveManifest(manifestJson, judgedBy);
        var entry = resolved.Entry is Reeve.Application.Versioning.PluginEntry.NotNative
            ? (Reeve.Application.Versioning.PluginEntry?)Reeve.Application.Versioning.PluginEntryResolver.JudgeWasmFloor(manifestJson, judgedBy)
            : resolved.Entry;
        return entry is Reeve.Application.Versioning.PluginEntry.Refused refusal
            && (refusal.Code == Reeve.Application.Versioning.PluginEntryRefusal.SdkIncompatible || refusal.UpgradeHostCures)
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

    internal static List<string>? BuildEntries(ManifestDocument manifest) =>
        manifest.Builds?.Select(build => $"{build.TargetFramework}/{manifest.DllAssetName}").ToList();

    internal static string AnomalyDigest(ManifestDocument manifest, string layerDigest) =>
        manifest.Builds is null
            ? manifest.Sha256
            : PluginArtifactStore.TryNormalizeDigest(layerDigest, out var normalized) ? normalized : layerDigest;

    internal static void RefuseBuildsOutsideOci(ManifestDocument manifest, PluginRepositoryProvider provider)
    {
        if (manifest.Builds is not null && provider != PluginRepositoryProvider.Oci)
            throw new PluginInstallFailedException("invalid_build", $"A {provider} release downloads one DLL and cannot declare 'builds'.");
    }

    internal static void RefuseDeclarationProblem(ManifestDocument manifest)
    {
        if (manifest.DeclaredProblem is { } problem)
            throw new PluginInstallFailedException(Reeve.PluginPackaging.PluginManifestReasons.InvalidDeclaration, problem);
        if (manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Native && manifest.Declared is null)
            throw new PluginInstallFailedException(
                Reeve.PluginPackaging.PluginManifestReasons.DeclarationMissing,
                Reeve.PluginPackaging.PluginManifestReasons.DeclarationMissingProblem(manifest.PluginTypeId, manifest.Version));
    }

    internal static bool IsWasm(string manifestJson)
    {
        try
        {
            return ParseManifest(manifestJson).Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm;
        }
        catch (PluginInstallFailedException)
        {
            return false;
        }
    }

    internal static bool IsUndeclaredNative(string manifestJson)
    {
        try
        {
            var manifest = ParseManifest(manifestJson);
            return manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Native && manifest.Declared is null;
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
            document.Loader,
            document.ModuleAssetName,
            document.AbiVersion,
            deployment,
            document.PluginTypeIdWasPadded,
            document.Builds,
            document.Declared,
            document.DeclaredProblem);
    }

    internal static void RefuseSignatureRetired(string? manifestJson)
    {
        if (Reeve.Application.Versioning.PluginManifestEra.IsSignedUnderRetiredAlgorithm(manifestJson))
            throw new PluginInstallFailedException(
                Reeve.Application.Versioning.PluginManifestEra.SignatureRetiredCode,
                Reeve.Application.Versioning.PluginManifestEra.SignatureRetiredMessage);
    }
}
