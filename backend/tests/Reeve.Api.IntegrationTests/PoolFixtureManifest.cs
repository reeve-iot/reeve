using System.Text.Json.Nodes;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Api.IntegrationTests;

internal static class PoolFixtureManifest
{
    public const string DllAssetName = "PluginForPool.dll";

    public const string ExportedTypeId = "pool-fixture";

    public const string RemoteTypeId = "pool-fixture-remote";

    public const string BlocksOnlyTypeId = "blocks-only";

    public const string BlocksOnlyDllAssetName = "PluginWithBlocksOnly.dll";

    public static string BlocksOnlyDllPath { get; } = PoolFixtureAssemblies.PathOf("PluginWithBlocksOnly");

    public static string BlocksOnlyJson(string version, string sha256) =>
        new JsonObject
        {
            ["pluginTypeId"] = BlocksOnlyTypeId,
            ["version"] = version,
            ["displayName"] = "Blocks only",
            ["dllAssetName"] = BlocksOnlyDllAssetName,
            ["minSdkVersion"] = DeclaredManifests.MinSdkVersion,
            ["sha256"] = sha256,
            [PluginDeclarationSchema.Member] = DeclaredManifests.Section(BlocksOnlyDllPath, BlocksOnlyTypeId),
        }.ToJsonString();

    public static string DllPath { get; } = PoolFixtureAssemblies.PathOf("PluginForPool");

    public static string SectionJson { get; } = DeclaredManifests.Section(DllPath, ExportedTypeId).ToJsonString();

    public static string RemoteSectionJson { get; } = DeclaredManifests.Section(DllPath, RemoteTypeId).ToJsonString();

    public static JsonNode Section() => JsonNode.Parse(SectionJson)!;

    public static JsonNode RemoteSection() => JsonNode.Parse(RemoteSectionJson)!;

    public static string Json(string version, string sha256) => Json(ExportedTypeId, version, sha256);

    public static string JsonWithEgress(string typeId, string version, string sha256)
    {
        var manifest = JsonNode.Parse(Json(typeId, version, sha256))!.AsObject();
        manifest["permissions"] = new JsonArray(
            JsonValue.Create(Reeve.PluginAbstractions.PluginPermissions.DevicesRead),
            JsonValue.Create(Reeve.PluginAbstractions.PluginPermissions.Settings),
            JsonValue.Create(Reeve.PluginAbstractions.PluginPermissions.HttpOutbound));
        manifest["hosts"] = new JsonArray(JsonValue.Create("example.org"));
        return manifest.ToJsonString();
    }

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
                JsonValue.Create(Reeve.PluginAbstractions.PluginPermissions.WorkloadsCommand),
                JsonValue.Create(Reeve.PluginAbstractions.PluginPermissions.Storage));
        }

        return manifest.ToJsonString();
    }
}
