using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceManagerReloadVersionResolutionTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "PIM_reload_" + Guid.NewGuid().ToString("N"));

    public PluginInstanceManagerReloadVersionResolutionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

#if DEBUG
    private const string Config = "Debug";
#else
    private const string Config = "Release";
#endif

    private static string FixtureOut() => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId", "bin", Config, TestBuildOutput.FixtureTargetFramework));

    private static bool FixtureAvailable() => Directory.Exists(FixtureOut());

    private static string WriteVersionInstall(string repoDir, string pluginTypeId, string entryDll, string version)
        => WriteVersionInstall(repoDir, pluginTypeId, entryDll, dirName: version, manifestVersion: version);

    private static string WriteVersionInstall(
        string repoDir, string pluginTypeId, string entryDll, string dirName, string manifestVersion)
    {
        var installDir = Path.Combine(repoDir, dirName);
        Directory.CreateDirectory(installDir);
        foreach (var dll in Directory.GetFiles(FixtureOut(), "*.dll"))
            File.Copy(dll, Path.Combine(installDir, Path.GetFileName(dll)), overwrite: true);
        File.Move(Path.Combine(installDir, "PluginWithDuplicateId.dll"), Path.Combine(installDir, entryDll), overwrite: true);
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{manifestVersion}}",
              "displayName": "Acme",
              "dllAssetName": "{{entryDll}}",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        return Path.Combine(installDir, entryDll);
    }

    [SkippableFact]
    public void Resolver_picks_the_newer_version_directory_after_an_update_is_installed()
    {
        Skip.IfNot(FixtureAvailable(),
            "fixture DLL not built in this configuration — the resolver requires a real managed assembly.");

        var repoDir = Path.Combine(_root, Guid.NewGuid().ToString("D"));
        WriteVersionInstall(repoDir, "acme", "AcmeAdapter.dll", "1.0.0");
        var expectedNew = WriteVersionInstall(repoDir, "acme", "AcmeAdapter.dll", "2.0.0");

        var resolved = PluginInstanceManager.ResolveInstalledAssemblyPath(
            new[] { _root }, "acme", null, NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, null);

        resolved.Should().BeOfType<PluginInstalledAssemblyResolution.Found>().Which.Path.Should().Be(expectedNew,
            "after an update writes a newer version dir, a reload must re-resolve to the NEWEST installed "
            + "version — this is the resolver Fix A now calls instead of reusing the loaded (old) path");
    }

    [SkippableFact]
    public void Resolver_returns_the_only_installed_version_when_no_update_is_present()
    {
        Skip.IfNot(FixtureAvailable(),
            "fixture DLL not built in this configuration — the resolver requires a real managed assembly.");

        var repoDir = Path.Combine(_root, Guid.NewGuid().ToString("D"));
        var only = WriteVersionInstall(repoDir, "acme", "AcmeAdapter.dll", "1.0.0");

        var resolved = PluginInstanceManager.ResolveInstalledAssemblyPath(
            new[] { _root }, "acme", null, NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, null);

        resolved.Should().BeOfType<PluginInstalledAssemblyResolution.Found>().Which.Path.Should().Be(only, "with only the current version on disk, reload still resolves it (idempotent)");
    }

    [Fact]
    public void ReloadAssemblyPath_prefers_the_freshly_resolved_installed_path()
    {
        var loaded = "/var/lib/reeve/plugins/repo/1.0.0/Acme.dll";
        var resolvedNew = "/var/lib/reeve/plugins/repo/2.0.0/Acme.dll";

        PluginInstanceManager.ResolveReloadAssemblyPath(resolvedNew, loaded)
            .Should().Be(resolvedNew, "a resolved installed path wins over the currently-loaded path");
    }

    [Fact]
    public void ReloadAssemblyPath_falls_back_to_the_loaded_path_when_resolution_yields_nothing()
    {
        var loaded = "/var/lib/reeve/plugins/manual-drop/Acme.dll";

        PluginInstanceManager.ResolveReloadAssemblyPath(null, loaded)
            .Should().Be(loaded, "a manifest-less manual drop must still reload from where it was loaded");
    }

    [SkippableFact]
    public void Resolver_picks_the_exact_pinned_version_even_when_a_newer_dir_is_on_disk()
    {
        Skip.IfNot(FixtureAvailable(),
            "fixture DLL not built in this configuration — the resolver requires a real managed assembly.");

        var repoDir = Path.Combine(_root, Guid.NewGuid().ToString("D"));
        WriteVersionInstall(repoDir, "acme", "AcmeAdapter.dll", "2.8.0");
        var expectedPinned = WriteVersionInstall(repoDir, "acme", "AcmeAdapter.dll", "2.7.4");

        var resolved = PluginInstanceManager.ResolveInstalledAssemblyPath(
            new[] { _root }, "acme", targetVersion: "2.7.4", NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, null);

        resolved.Should().BeOfType<PluginInstalledAssemblyResolution.Found>().Which.Path.Should().Be(expectedPinned,
            "with a DB-pinned target version, the resolver must load THAT exact version's DLL even though "
            + "2.8.0 is lexicographically newer — loading the wrong version breaks rollback");
    }

    [SkippableFact]
    public void Resolver_matches_the_pinned_version_by_directory_name_when_the_manifest_version_has_drifted()
    {
        Skip.IfNot(FixtureAvailable(),
            "fixture DLL not built in this configuration — the resolver requires a real managed assembly.");

        var repoDir = Path.Combine(_root, Guid.NewGuid().ToString("D"));
        WriteVersionInstall(repoDir, "acme", "AcmeAdapter.dll", "2.8.0");
        var expectedPinned = WriteVersionInstall(
            repoDir, "acme", "AcmeAdapter.dll", dirName: "2.7.4", manifestVersion: "2.7.4.0");

        var resolved = PluginInstanceManager.ResolveInstalledAssemblyPath(
            new[] { _root }, "acme", targetVersion: "2.7.4", NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, null);

        resolved.Should().BeOfType<PluginInstalledAssemblyResolution.Found>().Which.Path.Should().Be(expectedPinned,
            "the pin matches the DIRECTORY NAME (== release.Version, the same source string as the DB pin), "
            + "so a drifted manifest version (2.7.4.0) must NOT defeat the match — that would return an empty "
            + "assembly path on a cold start and fault the instance, defeating the pin/rollback purpose");
    }

    [SkippableFact]
    public void Resolver_returns_null_when_the_pinned_version_dir_is_absent_on_disk()
    {
        Skip.IfNot(FixtureAvailable(),
            "fixture DLL not built in this configuration — the resolver requires a real managed assembly.");

        var repoDir = Path.Combine(_root, Guid.NewGuid().ToString("D"));
        WriteVersionInstall(repoDir, "acme", "AcmeAdapter.dll", "2.8.0");

        var resolved = PluginInstanceManager.ResolveInstalledAssemblyPath(
            new[] { _root }, "acme", targetVersion: "2.7.4", NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, null);

        resolved.Should().BeOfType<PluginInstalledAssemblyResolution.Missing>(
            "no on-disk dir matches the pinned version — the resolver must NOT fall back to a different "
            + "version (loading the wrong one is worse than not resolving); the caller decides what to do");
    }

    [SkippableFact]
    public void Resolver_with_null_target_version_selects_the_newest_installed_directory()
    {
        Skip.IfNot(FixtureAvailable(),
            "fixture DLL not built in this configuration — the resolver requires a real managed assembly.");

        var repoDir = Path.Combine(_root, Guid.NewGuid().ToString("D"));
        WriteVersionInstall(repoDir, "acme", "AcmeAdapter.dll", "1.0.0");
        var expectedNewest = WriteVersionInstall(repoDir, "acme", "AcmeAdapter.dll", "2.0.0");

        var result = PluginInstanceManager.ResolveInstalledAssemblyPath(
            new[] { _root }, "acme", targetVersion: null, NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, null);

        result.Should().BeOfType<PluginInstalledAssemblyResolution.Found>().Which.Path.Should().Be(expectedNewest);
    }

    [SkippableFact]
    public void Resolver_with_null_target_version_still_reaches_the_naming_convention_fallback()
    {
        Skip.IfNot(FixtureAvailable(),
            "fixture DLL not built in this configuration — the resolver requires a real managed assembly.");

        var installDir = Path.Combine(_root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(installDir);
        foreach (var dll in Directory.GetFiles(FixtureOut(), "*.dll"))
            File.Copy(dll, Path.Combine(installDir, Path.GetFileName(dll)), overwrite: true);
        File.Move(Path.Combine(installDir, "PluginWithDuplicateId.dll"),
            Path.Combine(installDir, "Reeve.Plugins.DuplicateId.dll"), overwrite: true);

        var result = PluginInstanceManager.ResolveInstalledAssemblyPath(
            new[] { _root }, "duplicate-id", targetVersion: null, NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, null);

        result.Should().BeOfType<PluginInstalledAssemblyResolution.Missing>();
    }

    [Fact]
    public void Resolver_returns_null_for_a_wasm_type_regardless_of_target_version()
    {
        var installDir = Path.Combine(_root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(installDir);
        File.WriteAllText(Path.Combine(installDir, "reeve-plugin.json"), """
            {
              "pluginTypeId": "acme.wasm",
              "version": "1.0.0",
              "loader": "wasm",
              "moduleAssetName": "plugin.wasm"
            }
            """);

        PluginInstanceManager.ResolveInstalledAssemblyPath(
                new[] { _root }, "acme.wasm", targetVersion: "1.0.0", NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, null)
            .Should().BeOfType<PluginInstalledAssemblyResolution.Missing>("wasm types have no managed entry DLL even with a pin");
        PluginInstanceManager.ResolveInstalledAssemblyPath(
                new[] { _root }, "acme.wasm", targetVersion: null, NullLogger.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, null)
            .Should().BeOfType<PluginInstalledAssemblyResolution.Missing>("wasm types have no managed entry DLL without a pin");
    }
}
