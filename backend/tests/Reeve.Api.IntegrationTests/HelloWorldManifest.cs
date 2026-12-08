using System.Text.Json.Nodes;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Api.IntegrationTests;

internal static class HelloWorldManifest
{
    public const string DllAssetName = "HelloWorldPlugin.dll";

    public const string ExportedTypeId = "hello-world";

    public static string DllPath { get; } = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "HelloWorldPlugin", "bin", TestBuildOutput.Configuration, TestBuildOutput.FixtureTargetFramework, DllAssetName));

    public static string SectionJson { get; } = DeclaredManifests.Section(DllPath, ExportedTypeId).ToJsonString();

    public static JsonNode Section() => JsonNode.Parse(SectionJson)!;

    public static string Json(string pluginTypeId, string version, string sha256, IReadOnlyCollection<string>? permissions = null)
    {
        var manifest = new JsonObject
        {
            ["pluginTypeId"] = pluginTypeId,
            ["version"] = version,
            ["displayName"] = "Hello World Plugin",
            ["dllAssetName"] = DllAssetName,
            ["minSdkVersion"] = DeclaredManifests.MinSdkVersion,
            ["sha256"] = sha256,
            [PluginDeclarationSchema.Member] = Section(),
        };
        if (permissions is not null)
        {
            manifest["permissions"] = new JsonArray([.. permissions.Select(permission => (JsonNode?)JsonValue.Create(permission))]);
        }

        return manifest.ToJsonString();
    }
}
