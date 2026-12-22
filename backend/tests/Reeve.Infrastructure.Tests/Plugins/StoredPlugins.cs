using System.Text.Json.Nodes;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins;

internal static class StoredPlugins
{
    public const string Digest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public const string DisplayName = "Stored plugin";
    public const string EntryAssembly = "Acme.Driver.dll";

    public static JsonObject Manifest(
        string pluginTypeId, string version = "1.0.0", string? matcherType = null, bool withFactory = true, params BlockTypeDescriptor[] blocks) =>
        new()
        {
            ["pluginTypeId"] = pluginTypeId,
            ["displayName"] = DisplayName,
            ["version"] = version,
            ["dllAssetName"] = EntryAssembly,
            ["minSdkVersion"] = DeclaredManifests.MinSdkVersion,
            ["sha256"] = new string('b', 64),
            [PluginDeclarationSchema.Member] = PluginDeclarations.ToNode(new PluginDeclaration(
                PluginDeclarationSchema.Current,
                withFactory ? Factory(matcherType) : null,
                new PluginPartsDescriptor(blocks, [], []))),
        };

    private static PluginFactoryDescriptor Factory(string? matcherType) =>
        new(DisplayName, "A stored plugin", PluginCategory.InputOutput, [], [], [], [], [], true)
        {
            DiscoveryMatchers = matcherType is null ? [] : [new PluginDiscoveryMatcher(matcherType, new Dictionary<string, string> { ["name"] = "acme" })],
        };
}
