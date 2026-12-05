using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Tests.Shared;

internal static class DeclaredManifests
{
    public static JsonObject Of(
        string assemblyPath, string pluginTypeId, string version = "1.0.0", Func<PluginTypeDescriptor, PluginTypeDescriptor>? adjust = null)
    {
        var descriptor = new PluginTypeDescriber().Describe(new DescribeTypeRequest(assemblyPath, pluginTypeId));
        if (adjust is not null)
        {
            descriptor = adjust(descriptor);
        }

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

    public static string Write(
        string directory, string assemblyPath, string pluginTypeId, string version = "1.0.0", Func<PluginTypeDescriptor, PluginTypeDescriptor>? adjust = null)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "reeve-plugin.json");
        File.WriteAllText(path, Of(assemblyPath, pluginTypeId, version, adjust).ToJsonString());
        return path;
    }

    public static void Declare(string manifestPath)
    {
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        var pluginTypeId = manifest["pluginTypeId"]!.GetValue<string>();
        var assemblyPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, manifest["dllAssetName"]!.GetValue<string>());
        PluginTypeDescriptor descriptor;
        try
        {
            descriptor = new PluginTypeDescriber().Describe(new DescribeTypeRequest(assemblyPath, pluginTypeId));
        }
        catch (Exception exception) when (exception is PoolCallException or IOException or BadImageFormatException)
        {
            descriptor = new PluginTypeDescriptor(pluginTypeId, null, new PluginPartsDescriptor([], [], []));
        }

        manifest[PluginDeclarationSchema.Member] = PluginDeclarations.ToNode(PluginDeclarations.Of(descriptor));
        File.WriteAllText(manifestPath, manifest.ToJsonString());
    }
}
