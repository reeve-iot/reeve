using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginNestedManifestReadersTests : IDisposable
{
    private const string NativeType = "native.type";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-nested-" + Guid.NewGuid().ToString("N"));
    private string RealDir => Path.Combine(_root, "repo", "1.0.0");
    private string WasmLayerDir => Path.Combine(_root, "repo", "2.1.0");
    private string PlantedDir => Path.Combine(WasmLayerDir, "2.1.0");

    public PluginNestedManifestReadersTests()
    {
        Write(RealDir, NativeManifest("1.0.0"));
        Write(WasmLayerDir, "{\"pluginTypeId\":\"wasm.type\",\"version\":\"2.1.0\",\"loader\":\"wasm\",\"moduleAssetName\":\"m.wasm\"}");
        Write(PlantedDir, NativeManifest("2.1.0"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string NativeManifest(string version) =>
        $"{{\"pluginTypeId\":\"{NativeType}\",\"version\":\"{version}\",\"dllAssetName\":\"Reeve.Plugins.Native.dll\"}}";

    private static void Write(string dir, string manifest)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), manifest);
    }

    [Fact]
    public void The_install_root_scan_offers_a_layers_own_manifest_and_not_one_planted_below_it()
    {
        var found = InstalledPluginManifest.ScanInstallRoot(_root);

        found.Select(m => m.DirectoryPath).Should().BeEquivalentTo(RealDir, WasmLayerDir);
    }

    [Fact]
    public void The_manifest_cache_scan_offers_the_same_set_as_the_direct_scan()
    {
        var cache = new InstalledPluginManifestCache();

        cache.ScanInstallRoot(_root).Select(m => m.DirectoryPath).Should().BeEquivalentTo(RealDir, WasmLayerDir);
    }

    [Fact]
    public void The_boot_pin_picks_the_types_own_directory_and_loads_nothing_for_a_version_only_a_planted_copy_claims()
    {
        var candidates = InstalledPluginManifest.ScanInstallRoot(_root).Where(m => m.PluginTypeId == NativeType).ToList();

        InstalledPluginFiles.PickInstalledManifest(candidates, "1.0.0")!.DirectoryPath.Should().Be(RealDir);
        InstalledPluginFiles.PickInstalledManifest(candidates, "2.1.0").Should().BeNull();
    }

    [Fact]
    public void The_uninstall_sweep_deletes_only_the_types_own_directories()
    {
        var deleted = PluginInstalledArtifacts.TryDeleteInstalledArtifactsByType(
            new PluginsOptions { CustomPluginsDirectory = _root }, NativeType, onResult: null);

        deleted.Should().Be(1);
        Directory.Exists(RealDir).Should().BeFalse();
        Directory.Exists(WasmLayerDir).Should().BeTrue("the wasm plugin's layer is not the native type's artifact");
        Directory.Exists(PlantedDir).Should().BeTrue();
    }

    [Fact]
    public void A_manifest_in_a_directory_that_has_no_manifest_above_it_is_offered_whatever_its_depth()
    {
        var deep = Path.Combine(_root, "other", "a", "b", "c");
        Write(deep, NativeManifest("3.0.0"));

        InstalledPluginManifest.ScanInstallRoot(_root).Select(m => m.DirectoryPath).Should().Contain(deep);
    }
}
