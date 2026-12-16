using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginManifestEntryAssetTests
{
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";

    [Fact]
    public void ParseManifest_reads_the_dllAssetName()
    {
        var manifest = $$"""
            {
              "pluginTypeId": "my-plugin",
              "version": "1.0.0",
              "displayName": "My Plugin",
              "dllAssetName": "MyPlugin.dll",
              "sha256": "{{Sha256}}"
            }
            """;

        var result = PluginReleaseManifest.ParseManifest(manifest);

        result.DllAssetName.Should().Be("MyPlugin.dll");
    }

    [Fact]
    public void ParseManifest_rejects_a_manifest_without_an_entry_asset()
    {
        var manifest = $$"""
            {
              "pluginTypeId": "my-plugin",
              "version": "1.0.0",
              "displayName": "My Plugin",
              "sha256": "{{Sha256}}"
            }
            """;

        var action = () => PluginReleaseManifest.ParseManifest(manifest);

        action.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("invalid_manifest");
    }
}
