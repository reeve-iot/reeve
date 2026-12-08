using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmHardeningTests
{
    [Fact]
    public void TryRead_rejects_wasm_manifest_with_path_traversal_module_name()
    {
        var dir = NewTempDir();
        WriteManifest(dir, moduleAssetName: "../escape.wasm");

        InstalledPluginManifest.TryRead(dir).Should().BeNull(
            "a moduleAssetName with path separators must be refused at load (defence-in-depth parity with dllAssetName)");
    }

    [Fact]
    public void TryRead_rejects_wasm_manifest_with_absent_module_name()
    {
        var dir = NewTempDir();
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), """
            { "pluginTypeId": "x", "loader": "wasm", "abiVersion": "1.0.0", "sha256": "0" }
            """);

        InstalledPluginManifest.TryRead(dir).Should().BeNull();
    }

    [Fact]
    public void TryRead_accepts_valid_wasm_manifest_and_reads_abiVersion()
    {
        var dir = NewTempDir();
        WriteManifest(dir, moduleAssetName: "plugin.wasm");

        var m = InstalledPluginManifest.TryRead(dir);

        m.Should().NotBeNull();
        m!.LoaderKind.Should().Be(PluginLoaderKind.Wasm);
        m.ModuleAssetName.Should().Be("plugin.wasm");
        m.AbiVersion.Should().Be("1.0.0");
    }

    [Theory]
    [InlineData("block", WasmPluginKind.Block)]
    [InlineData("", WasmPluginKind.Block)]
    [InlineData("notification-sink", WasmPluginKind.NotificationSink)]
    [InlineData("http-endpoint", WasmPluginKind.HttpEndpoint)]
    [InlineData("httpendpoint", WasmPluginKind.HttpEndpoint)]
    [InlineData("blokc", WasmPluginKind.Unknown)]
    public void Parse_maps_unrecognized_kind_to_Unknown_not_Block(string kind, WasmPluginKind expected)
    {
        var json = $$"""{ "pluginTypeId": "x", "kind": "{{kind}}", "workflowBlocks": [] }""";

        WasmDescriptorJson.Parse(json).Kind.Should().Be(expected);
    }

    private static string NewTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "WasmHardeningTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteManifest(string dir, string moduleAssetName) =>
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "reeve.test.wasm",
              "loader": "wasm",
              "minSdkVersion": "1.0.0",
              "moduleAssetName": "{{moduleAssetName}}",
              "abiVersion": "1.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
}
