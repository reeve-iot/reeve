using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmPluginLoaderTests
{
    private readonly ILogger<PluginLoader> _logger = Substitute.For<ILogger<PluginLoader>>();
    private readonly IServiceScopeFactory _scopeFactory = EmptyInstallRecords.Scopes();

    private static IOptions<PluginsOptions> DefaultOptions => Options.Create(new PluginsOptions());
    private static IOptions<PluginOAuthOptions> DefaultOAuthOptions => Options.Create(new PluginOAuthOptions());

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "WasmPluginLoaderTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CreateWasmInstall(string root, string pluginTypeId, string moduleAssetName)
    {
        var installDir = Path.Combine(root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(installDir);
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "Wasm Hello",
              "loader": "wasm",
              "moduleAssetName": "{{moduleAssetName}}",
              "abiVersion": "1.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(installDir, moduleAssetName), [0x00, 0x61, 0x73, 0x6D]);
    }

    private static string FixtureOutputDir(string fixtureName)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixtureName, "bin", config, TestBuildOutput.FixtureTargetFramework));
    }

    [Fact]
    public void Load_loads_native_plugin_from_manifest()
    {
        if (!Directory.Exists(FixtureOutputDir("PluginWithDuplicateId"))) return;

        var tempDir = CreateTempDir();

        var nativeDir = Path.Combine(tempDir, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(nativeDir);
        foreach (var dll in Directory.GetFiles(FixtureOutputDir("PluginWithDuplicateId"), "*.dll"))
            File.Copy(dll, Path.Combine(nativeDir, Path.GetFileName(dll)), overwrite: true);
        File.Move(Path.Combine(nativeDir, "PluginWithDuplicateId.dll"), Path.Combine(nativeDir, "AcmeFooAdapter.dll"));
        File.WriteAllText(Path.Combine(nativeDir, "reeve-plugin.json"), """
            {
              "pluginTypeId": "duplicate-id",
              "version": "1.0.0",
              "displayName": "Acme Foo",
              "dllAssetName": "AcmeFooAdapter.dll",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);

        var loader = new PluginLoader(_logger, _scopeFactory, DefaultOptions, DefaultOAuthOptions, TestTypeRegistry.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(_scopeFactory));

        var (factories, _, workflowBlockRegistrations, _, _, _) = loader.Load(tempDir);

        factories.Should().ContainKey("duplicate-id", "the native managed-DLL lane must still load its factory");
        workflowBlockRegistrations.Should().BeEmpty();
    }

    [Fact]
    public void Load_does_not_register_wasm_installs_the_boot_loader_is_native_only()
    {
        var tempDir = CreateTempDir();
        CreateWasmInstall(tempDir, pluginTypeId: "wasm-hello", moduleAssetName: "hello.wasm");
        CreateWasmInstall(tempDir, pluginTypeId: "wasm-notify", moduleAssetName: "notify.wasm");

        var loader = new PluginLoader(_logger, _scopeFactory, DefaultOptions, DefaultOAuthOptions, TestTypeRegistry.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(_scopeFactory));

        var (factories, _, workflowBlockRegistrations, _, triggerRegistrations, instanceless) = loader.Load(tempDir);

        factories.Should().NotContainKey("wasm-hello",
            "PluginLoader.Load is native-only — WASM types are registered by the registrar at boot");
        factories.Should().NotContainKey("wasm-notify");
        workflowBlockRegistrations.Should().BeEmpty(
            "a loader:\"wasm\" manifest must NOT produce a workflow-block registration through Load()");
        triggerRegistrations.Should().BeEmpty();
        instanceless.Should().BeEmpty(
            "WASM Block/Trigger instanceless bookkeeping is done on the live registry by the registrar, not in Load()");
    }
}
