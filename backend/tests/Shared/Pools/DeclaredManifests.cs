using Reeve.PluginPackaging.Loading;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Tests.Shared;

internal static class DeclaredManifests
{
    public static readonly string MinSdkVersion = Reeve.PluginPackaging.SemVer.TryParse(
        typeof(Reeve.PluginAbstractions.IPluginFactory).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        out var sdk) && sdk != default ? sdk.ToString() : throw new InvalidOperationException("The loaded SDK assembly carries no version.");

    public static JsonNode Section(
        string assemblyPath, string exportedTypeId, Func<PluginTypeDescriptor, PluginTypeDescriptor>? adjust = null)
    {
        var descriptor = new PluginTypeDescriber().Describe(assemblyPath, exportedTypeId);
        if (adjust is not null)
        {
            descriptor = adjust(descriptor);
        }

        return PluginDeclarations.ToNode(PluginDeclarations.Of(descriptor));
    }

    public static JsonObject Of(
        string assemblyPath, string pluginTypeId, string version = "1.0.0", Func<PluginTypeDescriptor, PluginTypeDescriptor>? adjust = null,
        string? describedAs = null)
    {
        return new JsonObject
        {
            ["pluginTypeId"] = pluginTypeId,
            ["displayName"] = pluginTypeId,
            ["version"] = version,
            ["loader"] = "native",
            ["dllAssetName"] = Path.GetFileName(assemblyPath),
            ["minSdkVersion"] = DeclaredManifests.MinSdkVersion,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assemblyPath))).ToLowerInvariant(),
            [PluginDeclarationSchema.Member] = Section(assemblyPath, describedAs ?? pluginTypeId, adjust),
        };
    }

    public static string Write(
        string directory, string assemblyPath, string pluginTypeId, string version = "1.0.0", Func<PluginTypeDescriptor, PluginTypeDescriptor>? adjust = null,
        string? describedAs = null)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "reeve-plugin.json");
        File.WriteAllText(path, Of(assemblyPath, pluginTypeId, version, adjust, describedAs).ToJsonString());
        return path;
    }

    public static void Declare(string manifestPath, Func<PluginTypeDescriptor, PluginTypeDescriptor>? adjust = null)
    {
        var (manifest, pluginTypeId, assemblyPath) = Read(manifestPath);
        var descriptor = new PluginTypeDescriber().Describe(assemblyPath, pluginTypeId);
        Write(manifestPath, manifest, adjust is null ? descriptor : adjust(descriptor));
    }

    public static void DeclareEmpty(string manifestPath)
    {
        var (manifest, pluginTypeId, _) = Read(manifestPath);
        Write(manifestPath, manifest, new PluginTypeDescriptor(pluginTypeId, null, new PluginPartsDescriptor([], [], [])));
    }

    private static (JsonObject Manifest, string PluginTypeId, string AssemblyPath) Read(string manifestPath)
    {
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        var pluginTypeId = manifest["pluginTypeId"]!.GetValue<string>();
        var assemblyPath = Path.Combine(Path.GetDirectoryName(manifestPath)!, manifest["dllAssetName"]!.GetValue<string>());
        return (manifest, pluginTypeId, assemblyPath);
    }

    private static void Write(string manifestPath, JsonObject manifest, PluginTypeDescriptor descriptor)
    {
        manifest[PluginDeclarationSchema.Member] = PluginDeclarations.ToNode(PluginDeclarations.Of(descriptor));
        File.WriteAllText(manifestPath, manifest.ToJsonString());
    }
}
