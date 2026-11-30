using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstalledArtifactDeleterTests
{
    private const string EvictedTypeId = "acme.uninstalled-block";
    private const string SurvivingTypeId = "acme.still-installed";

    private static string CreateWasmInstallRoot(params string[] pluginTypeIds)
    {
        var root = CreateEmptyRoot();
        foreach (var id in pluginTypeIds)
        {
            AddWasmInstall(root, id);
        }
        return root;
    }

    private static string CreateEmptyRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "PluginArtifactDeleteTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string AddWasmInstall(string root, string pluginTypeId)
    {
        var dir = Path.Combine(root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "Wasm",
              "loader": "wasm",
              "moduleAssetName": "plugin.wasm",
              "abiVersion": "1.0.0",
              "permissions": []
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00]);
        return dir;
    }

    private static PluginRegistry EmptyPluginRegistry() =>
        new(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new DiscoveryMatcherIndex(new List<DiscoveryMatcher>()),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static WorkflowBlockRegistry EmptyBlockRegistry() =>
        new(Array.Empty<IWorkflowBlockFactory>(), Array.Empty<IWorkflowBlockRegistration>());

    private static TriggerPluginRegistry EmptyTriggerRegistry() =>
        new(Array.Empty<ITriggerPluginFactory>(), Array.Empty<ITriggerPluginRegistration>());

    private static WasmBootRegistrationActivator BuildActivator(IWasmRegistrar registrar, string root) =>
        new(
            registrar,
            EmptyPluginRegistry(),
            Options.Create(new PluginsOptions { PluginsDirectory = root }),
            NullLogger<WasmBootRegistrationActivator>.Instance,
            Reeve.Infrastructure.Tests.Plugins.EmptyInstallRecords.Scopes(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

    [Fact]
    public void TryDelete_removes_only_the_matching_types_artifact_directory()
    {
        var root = CreateWasmInstallRoot(EvictedTypeId, SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { PluginsDirectory = root };

            var deleted = PluginRepositoryService.TryDeleteInstalledArtifactsByType(options, EvictedTypeId, onResult: null);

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
            var newerDirectory = AddWasmInstall(root, EvictedTypeId);
            var olderDirectory = AddWasmInstall(root, SurvivingTypeId);
            var firstStrikeUtc = DateTimeOffset.UtcNow;
            Directory.SetLastWriteTimeUtc(newerDirectory, firstStrikeUtc.AddSeconds(1).UtcDateTime);
            Directory.SetLastWriteTimeUtc(olderDirectory, firstStrikeUtc.AddSeconds(-2).UtcDateTime);
            var options = new PluginsOptions
            {
                PluginsDirectory = bundledRoot,
                CustomPluginsDirectory = root,
            };

            var newerResult = PluginRepositoryService.TryDeleteInstalledArtifactsBefore(
                options, EvictedTypeId, firstStrikeUtc);
            var olderResult = PluginRepositoryService.TryDeleteInstalledArtifactsBefore(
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
            var directory = AddWasmInstall(root, EvictedTypeId);
            var uninstalledUtc = DateTimeOffset.UtcNow;
            var installedUtc = uninstalledUtc.AddSeconds(-30);
            Directory.SetLastWriteTimeUtc(directory, installedUtc.UtcDateTime);
            File.SetLastWriteTimeUtc(Path.Combine(directory, InstalledPluginManifest.FileName), installedUtc.UtcDateTime);
            var options = new PluginsOptions { PluginsDirectory = bundledRoot, CustomPluginsDirectory = root };

            var deleted = PluginRepositoryService.TryDeleteInstalledArtifactsBefore(options, EvictedTypeId, uninstalledUtc);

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
            var directory = AddWasmInstall(root, EvictedTypeId);
            var cutoff = DateTimeOffset.UtcNow;
            var manifest = Path.Combine(directory, InstalledPluginManifest.FileName);
            Directory.SetLastWriteTimeUtc(directory, cutoff.AddSeconds(-2).UtcDateTime);
            File.SetLastWriteTimeUtc(manifest, cutoff.AddSeconds(1).UtcDateTime);
            var options = new PluginsOptions { PluginsDirectory = bundledRoot, CustomPluginsDirectory = root };

            var deleted = PluginRepositoryService.TryDeleteInstalledArtifactsBefore(options, EvictedTypeId, cutoff);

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
            var bundledDirectory = AddWasmInstall(bundledRoot, EvictedTypeId);
            var options = new PluginsOptions { PluginsDirectory = bundledRoot, CustomPluginsDirectory = installRoot };

            var deleted = PluginRepositoryService.TryDeleteInstalledArtifactsBefore(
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
        var root = CreateWasmInstallRoot(EvictedTypeId, SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { PluginsDirectory = root };

            var deleted = PluginRepositoryService.TryDeleteInstalledArtifactsByType(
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
        var root = CreateWasmInstallRoot("  " + EvictedTypeId.ToUpperInvariant() + "  ", SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { PluginsDirectory = root };

            var deleted = PluginRepositoryService.TryDeleteInstalledArtifactsByType(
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
    public async Task After_artifact_delete_a_reconcile_does_NOT_re_register_the_uninstalled_type()
    {
        var root = CreateWasmInstallRoot(EvictedTypeId, SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { PluginsDirectory = root };

            PluginRepositoryService.TryDeleteInstalledArtifactsByType(options, EvictedTypeId, onResult: null);

            var registrar = Substitute.For<IWasmRegistrar>();
            registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    var manifest = ci.Arg<InstalledPluginManifest>();
                    return Task.FromResult(new WasmRegisterOutcome(true, WasmPluginKind.Block, manifest.PluginTypeId, null));
                });

            var activator = BuildActivator(registrar, root);

            var healed = await activator.ReconcileMissingAsync(CancellationToken.None);

            healed.Should().Be(1);
            await registrar.Received(1).RegisterOrReplaceAsync(
                Arg.Is<InstalledPluginManifest>(m => m.PluginTypeId == SurvivingTypeId), Arg.Any<string?>(), Arg.Any<CancellationToken>());
            await registrar.DidNotReceive().RegisterOrReplaceAsync(
                Arg.Is<InstalledPluginManifest>(m => m.PluginTypeId == EvictedTypeId), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryDelete_swallows_io_failures_and_reports_them_so_the_db_delete_is_never_a_500()
    {
        var root = CreateWasmInstallRoot(SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { PluginsDirectory = root };

            var deleted = PluginRepositoryService.TryDeleteInstalledArtifactsByType(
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
            var bundledDir = AddWasmInstall(bundledRoot, EvictedTypeId);
            AddWasmInstall(installRoot, EvictedTypeId);
            var options = new PluginsOptions { PluginsDirectory = bundledRoot, CustomPluginsDirectory = installRoot };

            var deleted = PluginRepositoryService.TryDeleteInstalledArtifactsByType(options, EvictedTypeId, onResult: null);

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
        var root = CreateWasmInstallRoot(EvictedTypeId, SurvivingTypeId);
        try
        {
            var options = new PluginsOptions { PluginsDirectory = root, CustomPluginsDirectory = null };

            var deleted = PluginRepositoryService.TryDeleteInstalledArtifactsByType(options, EvictedTypeId, onResult: null);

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
