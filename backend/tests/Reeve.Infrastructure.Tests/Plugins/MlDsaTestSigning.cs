global using PluginSignatureVerifier = Reeve.Infrastructure.Plugins.PluginSignatureVerifier;

using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed class MlDsaTestKey : IDisposable
{
    private readonly MLDsa key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);

    public string PublicKeyBase64 => Convert.ToBase64String(key.ExportMLDsaPublicKey());

    public SigningKeyCandidate Candidate(string? signedBy = null, bool pinned = false) => new(PublicKeyBase64, signedBy, pinned);

    public string SignPayload(byte[] payload) => Convert.ToBase64String(key.SignData(payload));

    public string SignBuild(string manifestJson, string targetFramework, string buildDirectory, string entryFileName) =>
        SignPayload(PluginBuildDigest.Payload(
            PluginBuildDigest.Compute(buildDirectory, entryFileName).Digest,
            PluginManifestDigest.Compute(manifestJson, targetFramework)));

    public string SignSingleFile(string manifestJson, string filePath) =>
        SignPayload(PluginBuildDigest.SingleFilePayload(Sha256Hex(filePath), PluginManifestDigest.Compute(manifestJson)));

    public string SignBuildV1(string buildDirectory, string entryFileName) =>
        SignPayload(Encoding.UTF8.GetBytes("reeve-build-v1:" + PluginBuildDigest.Compute(buildDirectory, entryFileName).Digest));

    public string WithBuildSignatures(string manifestJson, string layerDirectory, string entryFileName)
    {
        var signed = JsonNode.Parse(manifestJson)!.AsObject();
        foreach (var build in signed["builds"]!.AsArray())
        {
            var framework = build!["targetFramework"]!.GetValue<string>();
            build.AsObject().Remove("signature");
            build["signature"] = SignBuild(signed.ToJsonString(), framework, Path.Combine(layerDirectory, framework), entryFileName);
        }

        return signed.ToJsonString();
    }

    public string SignedSnapshotOfBuildsLayout(string layerDirectory, bool wrongSignature = false)
    {
        var manifestPath = Path.Combine(layerDirectory, "reeve-plugin.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        var unsigned = manifest.ToJsonString();
        var build = manifest["builds"]![0]!.AsObject();
        var framework = build["targetFramework"]!.GetValue<string>();
        build["signature"] = wrongSignature
            ? SignPayload(Encoding.UTF8.GetBytes("not the digest of the build"))
            : SignBuild(unsigned, framework, Path.Combine(layerDirectory, framework), manifest["dllAssetName"]!.GetValue<string>());
        return manifest.ToJsonString();
    }

    public void Dispose() => key.Dispose();

    public static string Sha256Hex(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
}

internal static class ManagedAssemblyBytes
{
    public static byte[] Create(string name, string? targetFramework)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        if (targetFramework is not null)
        {
            var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
            builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [targetFramework]));
        }

        builder.DefineDynamicModule("main");
        using var stream = new MemoryStream();
        builder.Save(stream);
        return stream.ToArray();
    }
}

internal static class BuildsLayout
{
    public static string Framework => $"net{Environment.Version.Major}.0";

    public static string Restage(string layerDirectory)
    {
        var manifestPath = Path.Combine(layerDirectory, "reeve-plugin.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        var buildDirectory = Path.Combine(layerDirectory, Framework);
        Directory.CreateDirectory(buildDirectory);
        foreach (var file in Directory.GetFiles(layerDirectory).Where(f => !string.Equals(Path.GetFileName(f), "reeve-plugin.json", StringComparison.Ordinal)))
            File.Move(file, Path.Combine(buildDirectory, Path.GetFileName(file)), overwrite: true);

        var build = new JsonObject { ["targetFramework"] = Framework, ["sha256"] = manifest["sha256"]!.DeepClone() };
        if (manifest["minSdkVersion"] is { } floor)
            build["minSdkVersion"] = floor.DeepClone();
        manifest.Remove("sha256");
        manifest.Remove("minSdkVersion");
        manifest["builds"] = new JsonArray(build);
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        return buildDirectory;
    }
}

internal static class FillerKey
{
    public static string Of(byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, 1952).ToArray());
}
