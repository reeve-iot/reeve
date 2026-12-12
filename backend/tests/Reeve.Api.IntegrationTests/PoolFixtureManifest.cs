using System.Text.Json.Nodes;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Api.IntegrationTests;

internal static class PoolFixtureManifest
{
    public const string DllAssetName = "PluginForPool.dll";

    public const string ExportedTypeId = "pool-fixture";

    public static string DllPath { get; } = PoolFixtureAssemblies.PathOf("PluginForPool");

    public static string SectionJson { get; } = DeclaredManifests.Section(DllPath, ExportedTypeId).ToJsonString();

    public static JsonNode Section() => JsonNode.Parse(SectionJson)!;

    public static string Json(string pluginTypeId, string version, string sha256)
    {
        var manifest = new JsonObject
        {
            ["pluginTypeId"] = pluginTypeId,
            ["version"] = version,
            ["displayName"] = "Pool fixture",
            ["dllAssetName"] = DllAssetName,
            ["minSdkVersion"] = DeclaredManifests.MinSdkVersion,
            ["sha256"] = sha256,
            [PluginDeclarationSchema.Member] = Section(),
        };
        return manifest.ToJsonString();
    }
}
