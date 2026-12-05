using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal static class PackedInstalls
{
    public static string Stage(string root, Guid installationId, string version, string fixture, string entryDll, string pluginTypeId)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var built = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", config, TestBuildOutput.FixtureTargetFramework));
        var versionDirectory = Path.Combine(root, installationId.ToString("D"), version);
        var buildDirectory = Path.Combine(versionDirectory, TestBuildOutput.FixtureTargetFramework);
        Directory.CreateDirectory(buildDirectory);
        foreach (var file in Directory.GetFiles(built))
            File.Copy(file, Path.Combine(buildDirectory, Path.GetFileName(file)), overwrite: true);

        var assemblyPath = Path.Combine(buildDirectory, entryDll);
        var manifest = DeclaredManifests.Of(assemblyPath, pluginTypeId, version);
        manifest.Remove("sha256");
        manifest["builds"] = new JsonArray(new JsonObject
        {
            ["targetFramework"] = TestBuildOutput.FixtureTargetFramework,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assemblyPath))).ToLowerInvariant(),
            ["minBackendVersion"] = "1.0.0",
        });
        File.WriteAllText(Path.Combine(versionDirectory, "reeve-plugin.json"), manifest.ToJsonString());
        return assemblyPath;
    }
}
