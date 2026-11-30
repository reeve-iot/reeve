using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginManifestLoaderKindTests
{
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";

    [Fact]
    public void ParseManifest_absent_loader_defaults_to_Native()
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

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.Loader.Should().Be(PluginLoaderKind.Native);
    }

    [Fact]
    public void ParseManifest_absent_loader_dllAssetName_is_present()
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

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.DllAssetName.Should().Be("MyPlugin.dll");
    }

    [Fact]
    public void ParseManifest_native_explicit_loader_defaults_to_Native()
    {
        var manifest = $$"""
            {
              "pluginTypeId": "my-plugin",
              "version": "1.0.0",
              "displayName": "My Plugin",
              "loader": "native",
              "dllAssetName": "MyPlugin.dll",
              "sha256": "{{Sha256}}"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.Loader.Should().Be(PluginLoaderKind.Native);
    }

    [Fact]
    public void ParseManifest_wasm_loader_parses_loader_kind()
    {
        var manifest = $$"""
            {
              "pluginTypeId": "my-wasm-plugin",
              "version": "1.0.0",
              "displayName": "My WASM Plugin",
              "loader": "wasm",
              "moduleAssetName": "my_plugin.wasm",
              "abiVersion": "1.0.0",
              "sha256": "{{Sha256}}"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.Loader.Should().Be(PluginLoaderKind.Wasm);
    }

    [Fact]
    public void ParseManifest_wasm_loader_parses_moduleAssetName()
    {
        var manifest = $$"""
            {
              "pluginTypeId": "my-wasm-plugin",
              "version": "1.0.0",
              "displayName": "My WASM Plugin",
              "loader": "wasm",
              "moduleAssetName": "my_plugin.wasm",
              "abiVersion": "1.0.0",
              "sha256": "{{Sha256}}"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.ModuleAssetName.Should().Be("my_plugin.wasm");
    }

    [Fact]
    public void ParseManifest_wasm_loader_parses_abiVersion()
    {
        var manifest = $$"""
            {
              "pluginTypeId": "my-wasm-plugin",
              "version": "1.0.0",
              "displayName": "My WASM Plugin",
              "loader": "wasm",
              "moduleAssetName": "my_plugin.wasm",
              "abiVersion": "1.0.0",
              "sha256": "{{Sha256}}"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.AbiVersion.Should().Be("1.0.0");
    }

    [Theory]
    [InlineData("my plugin.wasm")]
    [InlineData("../evil.wasm")]
    [InlineData("plugin.dll")]
    [InlineData("plugin.WASM")]
    [InlineData("")]
    public void ParseManifest_wasm_loader_invalid_moduleAssetName_throws(string badName)
    {
        var manifest = $$"""
            {
              "pluginTypeId": "my-wasm-plugin",
              "version": "1.0.0",
              "displayName": "My WASM Plugin",
              "loader": "wasm",
              "moduleAssetName": "{{badName}}",
              "abiVersion": "1.0.0",
              "sha256": "{{Sha256}}"
            }
            """;

        var action = () => PluginRepositoryService.ParseManifest(manifest);

        action.Should()
            .Throw<PluginInstallFailedException>(because: $"moduleAssetName '{badName}' should be rejected");
    }

    [Theory]
    [InlineData("plugin.wasm")]
    [InlineData("my-plugin.wasm")]
    [InlineData("My.Plugin.v1.wasm")]
    [InlineData("plugin_v2.3.wasm")]
    public void ParseManifest_wasm_loader_valid_moduleAssetName_patterns_accepted(string goodName)
    {
        var manifest = $$"""
            {
              "pluginTypeId": "my-wasm-plugin",
              "version": "1.0.0",
              "displayName": "My WASM Plugin",
              "loader": "wasm",
              "moduleAssetName": "{{goodName}}",
              "abiVersion": "1.0.0",
              "sha256": "{{Sha256}}"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.ModuleAssetName.Should().Be(goodName);
    }

    [Theory]
    [InlineData("\"loader\": \"native\"", "invalid_manifest")]
    [InlineData("\"loader\": \"wasm\", \"moduleAssetName\": \"my_plugin.wasm\", \"abiVersion\": \"99.0\"", "unsupported_abi")]
    [InlineData("\"loader\": \"wasm\", \"abiVersion\": \"1.0.0\"", "invalid_manifest")]
    [InlineData("\"loader\": \"wasm\", \"moduleAssetName\": \"my_plugin.wasm\"", "invalid_manifest")]
    [InlineData("\"loader\": \"wasm\", \"moduleAssetName\": \"my_plugin.wasm\", \"abiVersion\": \"   \"", "invalid_manifest")]
    [InlineData("\"loader\": \"wasm\", \"dllAssetName\": \"MyPlugin.dll\", \"moduleAssetName\": \"my_plugin.wasm\", \"abiVersion\": \"1.0.0\"", "invalid_manifest")]
    [InlineData("\"loader\": \"native\", \"dllAssetName\": \"MyPlugin.dll\", \"moduleAssetName\": \"my_plugin.wasm\"", "invalid_manifest")]
    [InlineData("\"loader\": \"native\", \"dllAssetName\": \"MyPlugin.dll\", \"abiVersion\": \"1.0.0\"", "invalid_manifest")]
    [InlineData("\"dllAssetName\": \"MyPlugin.dll\", \"moduleAssetName\": \"my_plugin.wasm\"", "invalid_manifest")]
    [InlineData("\"loader\": \"foo\", \"dllAssetName\": \"MyPlugin.dll\"", "invalid_manifest")]
    [InlineData("\"loader\": 42, \"dllAssetName\": \"MyPlugin.dll\"", "invalid_manifest")]
    public void ParseManifest_an_inconsistent_loader_declaration_is_rejected(string fields, string reason)
    {
        var manifest = $$"""
            {
              "pluginTypeId": "my-plugin",
              "version": "1.0.0",
              "displayName": "My Plugin",
              {{fields}},
              "sha256": "{{Sha256}}"
            }
            """;

        var action = () => PluginRepositoryService.ParseManifest(manifest);

        action.Should()
            .Throw<PluginInstallFailedException>()
            .Which.Reason.Should().Be(reason);
    }

    [Theory]
    [InlineData("native", PluginLoaderKind.Native)]
    [InlineData("Native", PluginLoaderKind.Native)]
    [InlineData("NATIVE", PluginLoaderKind.Native)]
    [InlineData("wasm", PluginLoaderKind.Wasm)]
    [InlineData("Wasm", PluginLoaderKind.Wasm)]
    [InlineData("WASM", PluginLoaderKind.Wasm)]
    public void ParseManifest_loader_is_case_insensitive(string raw, PluginLoaderKind expected)
    {
        var assets = expected == PluginLoaderKind.Wasm
            ? "\"moduleAssetName\": \"my_plugin.wasm\", \"abiVersion\": \"1.0.0\""
            : "\"dllAssetName\": \"MyPlugin.dll\"";
        var manifest = $$"""
            {
              "pluginTypeId": "my-plugin",
              "version": "1.0.0",
              "displayName": "My Plugin",
              "loader": "{{raw}}",
              {{assets}},
              "sha256": "{{Sha256}}"
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.Loader.Should().Be(expected);
    }

    [Fact]
    public void ParseManifest_wasm_manifest_parses_permissions_correctly()
    {
        var manifest = $$"""
            {
              "pluginTypeId": "my-wasm-plugin",
              "version": "1.0.0",
              "displayName": "My WASM Plugin",
              "loader": "wasm",
              "moduleAssetName": "my_plugin.wasm",
              "abiVersion": "1.0.0",
              "sha256": "{{Sha256}}",
              "permissions": [
                "devices.read",
                { "code": "http.outbound", "required": true }
              ],
              "hosts": ["*"]
            }
            """;

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.Loader.Should().Be(PluginLoaderKind.Wasm);
        result.Permissions.Codes.Should().Contain("devices.read");
        result.Permissions.Codes.Should().Contain("http.outbound");
        result.Permissions.RequiredCodes.Should().Contain("http.outbound");
    }

    [Fact]
    public void ParseManifest_native_manifest_has_null_wasm_fields()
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

        var result = PluginRepositoryService.ParseManifest(manifest);

        result.ModuleAssetName.Should().BeNull();
        result.AbiVersion.Should().BeNull();
    }
}
