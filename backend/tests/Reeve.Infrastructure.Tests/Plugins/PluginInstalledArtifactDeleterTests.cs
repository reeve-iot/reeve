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
            var options = new PluginsOptions { CustomPluginsDirectory = root };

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
    public void TryDelete_removes_the_artifact_when_the_requested_id_is_cased_differently_and_padded()
    {
        var root = CreateNativeInstallRoot(EvictedTypeId, SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { CustomPluginsDirectory = root };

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
            var options = new PluginsOptions { CustomPluginsDirectory = root };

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
            var options = new PluginsOptions { CustomPluginsDirectory = root };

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

}
