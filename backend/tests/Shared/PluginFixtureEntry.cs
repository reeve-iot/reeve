using System.Security.Cryptography;

namespace Reeve.Tests.Shared;

internal static class PluginFixtureEntry
{
    public const string MinSdkVersion = "1.0.0";

    public static readonly string FilePath = Locate();

    public static readonly string Sha256 = Sha256Of(File.ReadAllBytes(FilePath));

    public static string DeclaredSection { get; } = DeclaredManifests.Section(FilePath, "duplicate-id").ToJsonString();

    public static string Sha256Of(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static string Locate()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId",
            "bin", config, TestBuildOutput.FixtureTargetFramework, "PluginWithDuplicateId.dll"));
    }
}
