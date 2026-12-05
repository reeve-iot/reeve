using System.Text.Json.Nodes;
using Reeve.PluginHost.Protocol.Plugins.Declarations;

namespace Reeve.Api.IntegrationTests;

internal static class HelloWorldManifest
{
    public const string DllAssetName = "HelloWorldPlugin.dll";

    public const string ExportedTypeId = "hello-world";

    public static string DllPath { get; } = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "examples", "HelloWorldPlugin", "bin", BuildConfiguration, TestBuildOutput.FixtureTargetFramework, DllAssetName));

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
            ["sha256"] = sha256,
            [PluginDeclarationSchema.Member] = Section(),
        };
        if (permissions is not null)
        {
            manifest["permissions"] = new JsonArray([.. permissions.Select(permission => (JsonNode?)JsonValue.Create(permission))]);
        }

        return manifest.ToJsonString();
    }

#if DEBUG
    private const string BuildConfiguration = "Debug";
#else
    private const string BuildConfiguration = "Release";
#endif
}
