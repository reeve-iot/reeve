using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Reflection.Emit;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceManagerAssemblyPathTests : IDisposable
{
    private readonly string _bundled =
        Path.Combine(Path.GetTempPath(), "PIM_bundled_" + Guid.NewGuid().ToString("N"));
    private readonly string _custom =
        Path.Combine(Path.GetTempPath(), "PIM_custom_" + Guid.NewGuid().ToString("N"));

    public PluginInstanceManagerAssemblyPathTests()
    {
        Directory.CreateDirectory(_bundled);
        Directory.CreateDirectory(_custom);
    }

    public void Dispose()
    {
        try { Directory.Delete(_bundled, true); } catch { }
        try { Directory.Delete(_custom, true); } catch { }
    }

    private static string WriteManagedFixtureInstall(string root, string pluginTypeId, string entryDll)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixtureOut = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId", "bin", config, TestBuildOutput.FixtureTargetFramework));
        var installDir = Path.Combine(root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(installDir);
        foreach (var dll in Directory.GetFiles(fixtureOut, "*.dll"))
            File.Copy(dll, Path.Combine(installDir, Path.GetFileName(dll)), overwrite: true);
        File.Move(Path.Combine(installDir, "PluginWithDuplicateId.dll"), Path.Combine(installDir, entryDll));
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "Acme",
              "dllAssetName": "{{entryDll}}",
              "minSdkVersion": "1.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        return Path.Combine(installDir, entryDll);
    }

    [Fact]
    public void Resolves_a_manifest_install_living_in_the_custom_root()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        if (!Directory.Exists(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId", "bin", config, TestBuildOutput.FixtureTargetFramework))))
            return;

        var expected = WriteManagedFixtureInstall(_custom, "duplicate-id", "AcmeFooAdapter.dll");

        var resolved = PluginInstanceManager.ResolveInstalledAssemblyPath(
            new[] { _bundled, _custom }, "duplicate-id", null, NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current);

        resolved.Should().BeOfType<PluginInstalledAssemblyResolution.Found>().Which.Path.Should().Be(expected,
            "the path resolution must scan the custom root, not only AppContext.BaseDirectory/plugins");
    }

    [Fact]
    public void Returns_null_when_no_root_holds_the_plugin()
    {
        PluginInstanceManager.ResolveInstalledAssemblyPath(
            new[] { _bundled, _custom }, "no-such-plugin", null, NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current)
            .Should().BeOfType<PluginInstalledAssemblyResolution.Missing>();
    }

    [Fact]
    public void Reload_does_not_resolve_a_manifest_entry_for_a_newer_runtime()
    {
        var installDir = Path.Combine(_custom, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(installDir);
        var entry = Path.Combine(installDir, "Reeve.Plugins.Future.dll");
        var runtimeMajor = Reeve.Application.Versioning.HostRuntimeVersion.Current.Major;
        WriteTargetFrameworkAssembly(entry, $".NETCoreApp,Version=v{runtimeMajor + 1}.0");
        File.WriteAllText(Path.Combine(installDir, InstalledPluginManifest.FileName), """
            {"pluginTypeId":"future","version":"1.0.0","minSdkVersion":"1.0.0","dllAssetName":"Reeve.Plugins.Future.dll"}
            """);

        PluginInstanceManager.ResolveInstalledAssemblyPath(
                new[] { _custom }, "future", targetVersion: null, NullLogger.Instance, new Reeve.Application.Versioning.HostRuntimeVersion(runtimeMajor))
            .Should().BeOfType<PluginInstalledAssemblyResolution.Refused>().Which.Reason.Code
            .Should().Be(Reeve.Application.Versioning.PluginEntryRefusal.TargetFrameworkUnsupported);
    }

    [Fact]
    public void A_dll_below_a_manifest_directory_resolves_to_nothing()
    {
        var installDir = Path.Combine(_custom, Guid.NewGuid().ToString("D"), "1.0.0");
        var nested = Path.Combine(installDir, "dependencies");
        Directory.CreateDirectory(nested);
        WriteTargetFrameworkAssembly(Path.Combine(nested, "Reeve.Plugins.Future.dll"),
            $".NETCoreApp,Version=v{Reeve.Application.Versioning.HostRuntimeVersion.Current.Major}.0");
        File.WriteAllText(Path.Combine(installDir, InstalledPluginManifest.FileName), """
            {"pluginTypeId":"future","version":"1.0.0","minSdkVersion":"1.0.0","dllAssetName":"Missing.dll"}
            """);

        PluginInstanceManager.ResolveInstalledAssemblyPath(
                new[] { _custom }, "future", null, NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current)
            .Should().BeOfType<PluginInstalledAssemblyResolution.Missing>();
    }

    private static void WriteTargetFrameworkAssembly(string path, string targetFramework)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName("Reeve.Plugins.Future"), typeof(object).Assembly);
        var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
        builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [targetFramework]));
        builder.DefineDynamicModule("main");
        using var stream = File.Create(path);
        builder.Save(stream);
    }

    private string WriteVersionedFixtureInstall(string repoId, string pluginTypeId, string entryDll, string version)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixtureOut = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId", "bin", config, TestBuildOutput.FixtureTargetFramework));
        var installDir = Path.Combine(_custom, repoId, version);
        Directory.CreateDirectory(installDir);
        foreach (var dll in Directory.GetFiles(fixtureOut, "*.dll"))
            File.Copy(dll, Path.Combine(installDir, Path.GetFileName(dll)), overwrite: true);
        File.Move(Path.Combine(installDir, "PluginWithDuplicateId.dll"), Path.Combine(installDir, entryDll));
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{version}}",
              "displayName": "Acme",
              "dllAssetName": "{{entryDll}}",
              "minSdkVersion": "1.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        return Path.Combine(installDir, entryDll);
    }

    [Fact]
    public void Resolves_highest_semantic_version_not_lexicographically_greatest_directory()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        if (!Directory.Exists(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId", "bin", config, TestBuildOutput.FixtureTargetFramework))))
            return;

        var repoId = Guid.NewGuid().ToString("D");
        WriteVersionedFixtureInstall(repoId, "acme", "AcmeAdapter.dll", "2.8.0");
        var expected = WriteVersionedFixtureInstall(repoId, "acme", "AcmeAdapter.dll", "2.10.0");

        var resolved = PluginInstanceManager.ResolveInstalledAssemblyPath(
            new[] { _bundled, _custom }, "acme", null, NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current);

        resolved.Should().BeOfType<PluginInstalledAssemblyResolution.Found>().Which.Path.Should().Be(expected,
            "the resolver must load the highest SEMANTIC version (2.10.0), not the lexicographically-greatest directory name (2.8.0)");
    }
}
