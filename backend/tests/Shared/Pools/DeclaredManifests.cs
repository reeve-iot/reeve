using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;

namespace Reeve.Tests.Shared;

internal static class DeclaredManifests
{
    public static JsonObject Of(string assemblyPath, string pluginTypeId, string version = "1.0.0")
    {
        var descriptor = new PluginTypeDescriber().Describe(new DescribeTypeRequest(assemblyPath, pluginTypeId));
        return new JsonObject
        {
            ["pluginTypeId"] = pluginTypeId,
            ["displayName"] = pluginTypeId,
            ["version"] = version,
            ["loader"] = "native",
            ["dllAssetName"] = Path.GetFileName(assemblyPath),
            ["sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assemblyPath))).ToLowerInvariant(),
            [PluginDeclarationSchema.Member] = PluginDeclarations.ToNode(PluginDeclarations.Of(descriptor)),
        };
    }

    public static string Write(string directory, string assemblyPath, string pluginTypeId, string version = "1.0.0")
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "reeve-plugin.json");
        File.WriteAllText(path, Of(assemblyPath, pluginTypeId, version).ToJsonString());
        return path;
    }
}
