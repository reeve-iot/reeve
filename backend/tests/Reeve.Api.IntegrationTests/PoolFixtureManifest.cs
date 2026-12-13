using System.Text.Json.Nodes;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Api.IntegrationTests;

internal static class PoolFixtureManifest
{
    public const string DllAssetName = "PluginForPool.dll";

    public const string ExportedTypeId = "pool-fixture";

    public const string RemoteTypeId = "pool-fixture-remote";

    public static string DllPath { get; } = PoolFixtureAssemblies.PathOf("PluginForPool");

    public static string SectionJson { get; } = DeclaredManifests.Section(DllPath, ExportedTypeId).ToJsonString();

    public static string RemoteSectionJson { get; } = DeclaredManifests.Section(DllPath, RemoteTypeId).ToJsonString();

    public static JsonNode Section() => JsonNode.Parse(SectionJson)!;

    public static JsonNode RemoteSection() => JsonNode.Parse(RemoteSectionJson)!;

    public static string Json(string version, string sha256) => Json(ExportedTypeId, version, sha256);

    public static string Json(string typeId, string version, string sha256)
    {
        var remote = string.Equals(typeId, RemoteTypeId, StringComparison.Ordinal);
        var manifest = new JsonObject
        {
            ["pluginTypeId"] = typeId,
            ["version"] = version,
            ["displayName"] = remote ? "Pool fixture with endpoints" : "Pool fixture",
            ["dllAssetName"] = DllAssetName,
            ["minSdkVersion"] = DeclaredManifests.MinSdkVersion,
            ["sha256"] = sha256,
            [PluginDeclarationSchema.Member] = remote ? RemoteSection() : Section(),
        };
        if (remote)
        {
            manifest["permissions"] = new JsonArray(
                JsonValue.Create("devices.read"),
                JsonValue.Create(Reeve.PluginAbstractions.PluginPermissions.HttpEndpoints),
                JsonValue.Create(Reeve.PluginAbstractions.PluginPermissions.WorkloadsCommand));
        }

        return manifest.ToJsonString();
    }
}
