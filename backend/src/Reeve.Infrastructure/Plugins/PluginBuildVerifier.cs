using System.Security.Cryptography;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins;

internal sealed record VerifiedBuild(
    PluginBuildDeclaration Declaration, string Directory, string EntryPath, SignatureVerificationResult Signature);

internal sealed record VerifiedBuilds(IReadOnlyList<VerifiedBuild> Builds, SignatureVerificationResult Signature, bool IsList);

internal static class PluginBuildVerifier
{
    private const string InvalidBuildCode = "invalid_build";

    public static VerifiedBuilds Verify(
        string manifestJson, string layerDirectory, string dllAssetName, string? signedBy,
        IReadOnlyList<SigningKeyCandidate> candidates)
    {
        var reading = PluginBuildsReader.Read(manifestJson);
        if (reading.InvalidDetail is { } invalid)
            throw new PluginInstallFailedException(InvalidBuildCode, invalid);
        if (reading.Builds.Count == 0)
            throw new PluginInstallFailedException("invalid_manifest", "The plugin manifest names no build.");

        var layerRoot = Path.GetFullPath(layerDirectory);
        RefuseNestedManifests(layerRoot);

        var verified = new List<VerifiedBuild>();
        foreach (var declared in reading.Builds)
        {
            try
            {
                verified.Add(VerifyBuild(manifestJson, declared, reading.IsList, layerRoot, dllAssetName, signedBy, candidates));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new PluginInstallFailedException(InvalidBuildCode,
                    $"Build {declared.TargetFramework ?? "flat"}: the layer could not be read ({ex.Message}).", ex);
            }
        }

        var common = verified[0].Signature;
        foreach (var build in verified.Skip(1))
            if (build.Signature.Status != common.Status
                || !string.Equals(build.Signature.VerifyingPublicKeyMlDsa65, common.VerifyingPublicKeyMlDsa65, StringComparison.Ordinal))
                throw Invalid($"Build {build.Declaration.TargetFramework} is {Describe(build.Signature)} but build "
                    + $"{verified[0].Declaration.TargetFramework} is {Describe(common)}; every build must verify alike.");
        return new VerifiedBuilds(verified, common, reading.IsList);
    }

    public static SignatureVerificationResult Revalidate(
        string manifestJson, string layerDirectory, string dllAssetName, string? signedBy,
        IReadOnlyList<SigningKeyCandidate> candidates)
    {
        var reading = PluginBuildsReader.Read(manifestJson);
        if (reading.InvalidDetail is { } invalid)
            throw new PluginInstallFailedException(InvalidBuildCode, invalid);
        if (reading.Builds.Count == 0)
            throw new PluginInstallFailedException("invalid_manifest", "The plugin manifest names no build.");

        var layerRoot = Path.GetFullPath(layerDirectory);
        var results = new List<(PluginBuildDeclaration Build, SignatureVerificationResult Result)>();
        foreach (var declared in reading.Builds)
        {
            var directory = declared.TargetFramework is null ? layerRoot : Path.GetFullPath(Path.Combine(layerRoot, declared.TargetFramework));
            var entry = Path.Combine(directory, dllAssetName);
            if (!directory.StartsWith(layerRoot, StringComparison.Ordinal) || !File.Exists(entry))
                throw Invalid($"Build {declared.TargetFramework ?? "flat"}: '{dllAssetName}' is missing from its directory.");
            results.Add((declared, PluginSignatureVerifier.VerifyBuild(
                entry, manifestJson, declared.TargetFramework, declared.Signature, signedBy, candidates)));
        }

        var common = results[0].Result;
        if (results.All(r => r.Result.Status == common.Status
                && string.Equals(r.Result.VerifyingPublicKeyMlDsa65, common.VerifyingPublicKeyMlDsa65, StringComparison.Ordinal)))
            return common;
        if (results.FirstOrDefault(r => r.Result.Status == SignatureStatus.VerificationFailed).Result is { } failed)
            return failed;
        throw Invalid("The builds do not verify alike.");
    }

    private static VerifiedBuild VerifyBuild(
        string manifestJson, PluginBuildDeclaration declared, bool isList, string layerRoot, string dllAssetName, string? signedBy,
        IReadOnlyList<SigningKeyCandidate> candidates)
    {
        var label = declared.TargetFramework ?? "flat";
        var directory = declared.TargetFramework is null
            ? layerRoot
            : Path.GetFullPath(Path.Combine(layerRoot, declared.TargetFramework));
        if (!directory.StartsWith(layerRoot, StringComparison.Ordinal))
            throw Invalid($"Build {label} names a directory outside the layer.");
        if (!Directory.Exists(directory))
            throw Invalid($"Build {label}: the layer has no '{declared.TargetFramework}/' directory.");

        var entry = Path.Combine(directory, dllAssetName);
        if (!File.Exists(entry))
            throw Invalid($"Build {label}: '{dllAssetName}' is missing from its directory.");

        if (!PluginAssemblyValidator.IsManagedAssembly(entry, out var assemblyReason))
            throw isList
                ? Invalid($"Build {label}: '{dllAssetName}' is not a valid .NET assembly ({assemblyReason}).")
                : new PluginInstallFailedException("invalid_assembly",
                    $"Asset '{dllAssetName}' is not a valid .NET assembly ({assemblyReason}).");

        if (declared.TargetFramework is not null)
            EnsureTargetFrameworkMatches(entry, declared.TargetFramework, label);

        var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entry))).ToLowerInvariant();
        if (!string.Equals(actual, declared.Sha256, StringComparison.Ordinal))
            throw Invalid($"Build {label}: sha256 of '{dllAssetName}' is {actual}, the manifest declares {declared.Sha256}.");

        var signature = PluginSignatureVerifier.VerifyBuild(
            entry, manifestJson, declared.TargetFramework, declared.Signature, signedBy, candidates);
        if (signature.Status == SignatureStatus.Verified
            && PluginFloorBound.Judge(declared.SdkFloor, entry) is { IsCompatible: false } belowBuild)
            throw new PluginInstallFailedException(belowBuild.ReasonCode!, $"Build {label}: {belowBuild.Message}");

        return new VerifiedBuild(declared, directory, entry, signature);
    }

    private static void EnsureTargetFrameworkMatches(string entry, string targetFramework, string label)
    {
        var attribute = PluginTargetFrameworkReader.Read(entry);
        if (attribute != new Version(PluginBuildsReader.FrameworkMajor(targetFramework), 0))
            throw Invalid($"Build {label}: its assembly targets {(attribute is null ? "no .NETCoreApp framework" : "net" + attribute)}, not {label}.");
    }

    public static void RefuseNestedManifests(string layerDirectory)
    {
        var layerRoot = Path.GetFullPath(layerDirectory);
        var options = new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive };
        try
        {
            foreach (var path in Directory.EnumerateFiles(layerRoot, InstalledPluginManifest.FileName, options))
                if (!string.Equals(Path.GetDirectoryName(path), layerRoot, StringComparison.Ordinal))
                    throw Invalid($"The layer carries '{Path.GetRelativePath(layerRoot, path)}'; {InstalledPluginManifest.FileName} belongs only at its top.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PluginInstallFailedException(InvalidBuildCode, $"The layer could not be read ({ex.Message}).", ex);
        }
    }

    private static string Describe(SignatureVerificationResult result) =>
        result.VerifyingPublicKeyMlDsa65 is { } key ? $"{result.Status} by key {key[..Math.Min(8, key.Length)]}" : result.Status.ToString();

    private static PluginInstallFailedException Invalid(string detail) => new(InvalidBuildCode, detail);
}
