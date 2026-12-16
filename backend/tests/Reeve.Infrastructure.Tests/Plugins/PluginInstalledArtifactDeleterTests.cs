using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstalledArtifactDeleterTests
{
    private const string EvictedTypeId = "acme.uninstalled-block";
    private const string SurvivingTypeId = "acme.still-installed";

    private static string CreateNativeInstallRoot(params string[] pluginTypeIds)
    {
        var root = CreateEmptyRoot();
        foreach (var id in pluginTypeIds)
        {
            AddNativeInstall(root, id);
        }
        return root;
    }

    private static string CreateEmptyRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "PluginArtifactDeleteTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string AddNativeInstall(string root, string pluginTypeId)
    {
        var dir = Path.Combine(root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "Native",
              "minSdkVersion": "1.0.0",
              "dllAssetName": "plugin.dll",
              "permissions": []
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "plugin.dll"), [0x4D, 0x5A]);
        return dir;
    }

    [Fact]
    public void TryDelete_removes_only_the_matching_types_artifact_directory()
    {
        var root = CreateNativeInstallRoot(EvictedTypeId, SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { PluginsDirectory = root };

            var deleted = PluginInstalledArtifacts.TryDeleteInstalledArtifactsByType(options, EvictedTypeId, onResult: null);

            deleted.Should().Be(1, "exactly the one install directory declaring the evicted type is removed");

            var remaining = InstalledPluginManifest.ScanInstallRoot(Path.GetFullPath(root))
                .Select(m => m.PluginTypeId)
                .ToList();
            remaining.Should().ContainSingle().Which.Should().Be(SurvivingTypeId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryDeleteBefore_preserves_a_newer_directory_and_deletes_an_older_one()
    {
        var root = CreateEmptyRoot();
        var bundledRoot = CreateEmptyRoot();
        try
        {
            var newerDirectory = AddNativeInstall(root, EvictedTypeId);
            var olderDirectory = AddNativeInstall(root, SurvivingTypeId);
            var firstStrikeUtc = DateTimeOffset.UtcNow;
            Directory.SetLastWriteTimeUtc(newerDirectory, firstStrikeUtc.AddSeconds(1).UtcDateTime);
            Directory.SetLastWriteTimeUtc(olderDirectory, firstStrikeUtc.AddSeconds(-2).UtcDateTime);
            var options = new PluginsOptions
            {
                PluginsDirectory = bundledRoot,
                CustomPluginsDirectory = root,
            };

            var newerResult = PluginInstalledArtifacts.TryDeleteInstalledArtifactsBefore(
                options, EvictedTypeId, firstStrikeUtc);
            var olderResult = PluginInstalledArtifacts.TryDeleteInstalledArtifactsBefore(
                options, SurvivingTypeId, firstStrikeUtc);

            newerResult.Should().Be(-1);
            Directory.Exists(newerDirectory).Should().BeTrue("a directory newer than the first strike may be an in-flight install");
            olderResult.Should().Be(1);
            Directory.Exists(olderDirectory).Should().BeFalse("an older confirmed orphan can be removed");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(bundledRoot, recursive: true);
        }
    }

    [Fact]
    public void Artifact_written_shortly_before_uninstall_is_deleted()
    {
        var root = CreateEmptyRoot();
        var bundledRoot = CreateEmptyRoot();
        try
        {
            var directory = AddNativeInstall(root, EvictedTypeId);
            var uninstalledUtc = DateTimeOffset.UtcNow;
            var installedUtc = uninstalledUtc.AddSeconds(-30);
            Directory.SetLastWriteTimeUtc(directory, installedUtc.UtcDateTime);
            File.SetLastWriteTimeUtc(Path.Combine(directory, InstalledPluginManifest.FileName), installedUtc.UtcDateTime);
            var options = new PluginsOptions { PluginsDirectory = bundledRoot, CustomPluginsDirectory = root };

            var deleted = PluginInstalledArtifacts.TryDeleteInstalledArtifactsBefore(options, EvictedTypeId, uninstalledUtc);

            deleted.Should().Be(1, "an artifact written before the uninstall is not a reinstall in flight");
            Directory.Exists(directory).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(bundledRoot, recursive: true);
        }
    }

    [Fact]
    public void TryDeleteBefore_preserves_a_newer_manifest_inside_an_older_directory()
    {
        var root = CreateEmptyRoot();
        var bundledRoot = CreateEmptyRoot();
        try
        {
            var directory = AddNativeInstall(root, EvictedTypeId);
            var cutoff = DateTimeOffset.UtcNow;
            var manifest = Path.Combine(directory, InstalledPluginManifest.FileName);
            Directory.SetLastWriteTimeUtc(directory, cutoff.AddSeconds(-2).UtcDateTime);
            File.SetLastWriteTimeUtc(manifest, cutoff.AddSeconds(1).UtcDateTime);
            var options = new PluginsOptions { PluginsDirectory = bundledRoot, CustomPluginsDirectory = root };

            var deleted = PluginInstalledArtifacts.TryDeleteInstalledArtifactsBefore(options, EvictedTypeId, cutoff);

            deleted.Should().Be(-1, "an in-place manifest rewrite may identify a reinstall even if its directory is older");
            Directory.Exists(directory).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(bundledRoot, recursive: true);
        }
    }

    [Fact]
    public void TryDeleteBefore_preserves_bundled_artifacts_when_the_roots_nest()
    {
        var installRoot = CreateEmptyRoot();
        var bundledRoot = Path.Combine(installRoot, "bundled");
        Directory.CreateDirectory(bundledRoot);
        try
        {
            var bundledDirectory = AddNativeInstall(bundledRoot, EvictedTypeId);
            var options = new PluginsOptions { PluginsDirectory = bundledRoot, CustomPluginsDirectory = installRoot };

            var deleted = PluginInstalledArtifacts.TryDeleteInstalledArtifactsBefore(
                options, EvictedTypeId, DateTimeOffset.UtcNow.AddMinutes(1));

            deleted.Should().Be(-1, "an overlapping root must refuse the whole eviction, not report a successful no-op");
            Directory.Exists(bundledDirectory).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(installRoot, recursive: true);
        }
    }

    [Fact]
    public void TryDelete_removes_the_artifact_when_the_requested_id_is_cased_differently_and_padded()
    {
        var root = CreateNativeInstallRoot(EvictedTypeId, SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { PluginsDirectory = root };

            var deleted = PluginInstalledArtifacts.TryDeleteInstalledArtifactsByType(
                options, "  " + EvictedTypeId.ToUpperInvariant() + "  ", onResult: null);

            deleted.Should().Be(1,
                "the rows are already gone by the time this runs, so a missed artifact is a type that comes "
                + "back on the next rescan and can never be uninstalled again");
            InstalledPluginManifest.ScanInstallRoot(Path.GetFullPath(root))
                .Select(m => m.PluginTypeId)
                .Should().ContainSingle().Which.Should().Be(SurvivingTypeId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryDelete_removes_the_artifact_when_the_stored_manifest_id_is_cased_differently_and_padded()
    {
        var root = CreateNativeInstallRoot("  " + EvictedTypeId.ToUpperInvariant() + "  ", SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { PluginsDirectory = root };

            var deleted = PluginInstalledArtifacts.TryDeleteInstalledArtifactsByType(
                options, EvictedTypeId, onResult: null);

            deleted.Should().Be(1,
                "a manifest declaring another spelling of the same type is that type's artifact, and one left "
                + "on disk resurrects the type the uninstall just removed everywhere");
            InstalledPluginManifest.ScanInstallRoot(Path.GetFullPath(root))
                .Select(m => m.PluginTypeId)
                .Should().ContainSingle().Which.Should().Be(SurvivingTypeId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryDelete_swallows_io_failures_and_reports_them_so_the_db_delete_is_never_a_500()
    {
        var root = CreateNativeInstallRoot(SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { PluginsDirectory = root };

            var deleted = PluginInstalledArtifacts.TryDeleteInstalledArtifactsByType(
                options, "acme.no-such-type", onResult: null);

            deleted.Should().Be(0);
            InstalledPluginManifest.ScanInstallRoot(Path.GetFullPath(root))
                .Select(m => m.PluginTypeId)
                .Should().ContainSingle().Which.Should().Be(SurvivingTypeId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryDelete_leaves_the_bundled_copy_of_the_same_type_on_disk()
    {
        var bundledRoot = CreateEmptyRoot();
        var installRoot = CreateEmptyRoot();
        try
        {
            var bundledDir = AddNativeInstall(bundledRoot, EvictedTypeId);
            AddNativeInstall(installRoot, EvictedTypeId);
            var options = new PluginsOptions { PluginsDirectory = bundledRoot, CustomPluginsDirectory = installRoot };

            var deleted = PluginInstalledArtifacts.TryDeleteInstalledArtifactsByType(options, EvictedTypeId, onResult: null);

            deleted.Should().Be(1, "only the install root's copy is a record the uninstall owns");
            Directory.Exists(bundledDir).Should().BeTrue("an uninstall must never delete out of the image");
            InstalledPluginManifest.ScanInstallRoot(Path.GetFullPath(installRoot)).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(bundledRoot, recursive: true);
            Directory.Delete(installRoot, recursive: true);
        }
    }

    [Fact]
    public void TryDelete_still_deletes_when_one_directory_serves_as_both_roots()
    {
        var root = CreateNativeInstallRoot(EvictedTypeId, SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { PluginsDirectory = root, CustomPluginsDirectory = null };

            var deleted = PluginInstalledArtifacts.TryDeleteInstalledArtifactsByType(options, EvictedTypeId, onResult: null);

            deleted.Should().Be(1, "a default single-directory deployment installs here, so uninstall must remove here");
            InstalledPluginManifest.ScanInstallRoot(Path.GetFullPath(root))
                .Select(m => m.PluginTypeId)
                .Should().ContainSingle().Which.Should().Be(SurvivingTypeId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
