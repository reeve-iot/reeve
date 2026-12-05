using System;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Persistence;
using Reeve.Plugins.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginLoaderVersionSelectionTests
{
    [Theory]
    [InlineData("2.2.7", "2.2.2", 1)]
    [InlineData("2.2.2", "2.2.7", -1)]
    [InlineData("2.2.0", "2.2.0", 0)]
    [InlineData("2.2.10", "2.2.9", 1)]
    [InlineData("1.0.0", "0.9.9", 1)]
    public void CompareInstalledVersions_OrdersBySemver(string a, string b, int expectedSign)
    {
        Math.Sign(PluginLoader.CompareInstalledVersions(a, b)).Should().Be(expectedSign);
    }

    [Fact]
    public void CompareInstalledVersions_ParseableBeatsUnparseableOrNull()
    {
        PluginLoader.CompareInstalledVersions("1.0.0", null).Should().BeGreaterThan(0);
        PluginLoader.CompareInstalledVersions(null, "1.0.0").Should().BeLessThan(0);
        PluginLoader.CompareInstalledVersions("1.0.0", "garbage").Should().BeGreaterThan(0);
    }

    [Fact]
    public void Manifest_TryRead_ParsesVersion()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reeve-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), """
                {
                  "pluginTypeId": "acme",
                  "version": "2.2.7",
                  "displayName": "Acme",
                  "dllAssetName": "Acme.dll",
                  "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
                }
                """);

            var manifest = InstalledPluginManifest.TryRead(dir);

            manifest.Should().NotBeNull();
            manifest!.Version.Should().Be("2.2.7");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Manifest_TryRead_MissingVersion_IsNull()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reeve-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), """
                {
                  "pluginTypeId": "acme",
                  "displayName": "Acme",
                  "dllAssetName": "Acme.dll",
                  "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
                }
                """);

            var manifest = InstalledPluginManifest.TryRead(dir);

            manifest.Should().NotBeNull();
            manifest!.Version.Should().BeNull();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Boot_refuses_and_records_a_manifest_entry_for_a_newer_runtime()
    {
        var root = Path.Combine(Path.GetTempPath(), "reeve-future-runtime-boot-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(install);
        try
        {
            var entry = Path.Combine(install, "Reeve.Plugins.Future.dll");
            var builder = new PersistedAssemblyBuilder(new AssemblyName("FuturePlugin"), typeof(object).Assembly);
            var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
            builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [$".NETCoreApp,Version=v{Reeve.Application.Versioning.HostRuntimeVersion.Current.Major + 1}.0"]));
            builder.DefineDynamicModule("main");
            using (var stream = File.Create(entry)) builder.Save(stream);
            File.WriteAllText(Path.Combine(install, InstalledPluginManifest.FileName), """
                {"pluginTypeId":"future","version":"2.0.0","dllAssetName":"Reeve.Plugins.Future.dll"}
                """);
            Reeve.Tests.Shared.DeclaredManifests.Declare(Path.Combine(install, InstalledPluginManifest.FileName));
            using var services = new ServiceCollection().BuildServiceProvider();
            var loader = new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new PluginsOptions { PluginsDirectory = root }),
                Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()),
                TestTypeRegistry.Create(),
                Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(services.GetRequiredService<IServiceScopeFactory>()));
            var ledger = new NativeBootLedger();

            var hot = loader.LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(install)!);
            var loaded = loader.Load(new[] { root }, ledger,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["future"] = "1.0.0" });

            hot.DeclineReason.Should().StartWith("target_framework_unsupported:");
            loaded.Factories.Should().BeEmpty();
            ledger.Occurrences.Should().ContainSingle()
                .Which.Should().Be(new BootOccurrence("future", "1.0.0", "target_framework_unsupported"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Boot_leaves_a_wasm_install_to_the_wasm_lane_without_a_refusal()
    {
        var root = Path.Combine(Path.GetTempPath(), "reeve-wasm-boot-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(install);
        try
        {
            File.WriteAllText(Path.Combine(install, InstalledPluginManifest.FileName), """
                {"pluginTypeId":"wasmy","version":"1.0.0","loader":"wasm","moduleAssetName":"wasmy.wasm","abiVersion":"1.0.0"}
                """);
            using var services = new ServiceCollection().BuildServiceProvider();
            var loader = new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new PluginsOptions { PluginsDirectory = root }),
                Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()),
                TestTypeRegistry.Create(),
                Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(services.GetRequiredService<IServiceScopeFactory>()));
            var ledger = new NativeBootLedger();

            var loaded = loader.Load(new[] { root }, ledger,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["wasmy"] = "1.0.0" });

            loaded.Factories.Should().BeEmpty();
            ledger.Occurrences.Should().BeEmpty("a wasm module is not a native entry and has nothing to refuse here");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Naming_convention_glob_does_not_load_a_dependency_below_a_manifest_install()
    {
        var root = Path.Combine(Path.GetTempPath(), "reeve-nested-glob-" + Guid.NewGuid().ToString("N"));
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "Fixtures", "PluginWithDuplicateId", "bin", config, TestBuildOutput.FixtureTargetFramework,
            "PluginWithDuplicateId.dll"));
        File.Exists(fixture).Should().BeTrue("the plugin fixtures are built by the fixture ProjectReference; a missing one must not pass this test silently");
        var install = Path.Combine(root, "repo", "1.0.0");
        var nested = Path.Combine(install, "dependencies");
        Directory.CreateDirectory(nested);
        try
        {
            File.Copy(fixture, Path.Combine(nested, "Reeve.Plugins.Dependency.dll"));
            File.WriteAllText(Path.Combine(install, InstalledPluginManifest.FileName), """
                {"pluginTypeId":"duplicate-id","version":"1.0.0","dllAssetName":"Missing.dll"}
                """);
            using var services = new ServiceCollection().BuildServiceProvider();
            var loader = new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new PluginsOptions { PluginsDirectory = root }),
                Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()),
                TestTypeRegistry.Create(),
                Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(services.GetRequiredService<IServiceScopeFactory>()));

            var loaded = loader.Load(new[] { root }, new NativeBootLedger(),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["duplicate-id"] = "1.0.0" });

            loaded.Factories.Should().NotContainKey("duplicate-id");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static InstalledPluginManifest ManifestAt(string version)
        => new(PluginTypeId: "matter", DllAssetName: "Reeve.Plugins.Matter.dll",
               DirectoryPath: $"/var/lib/reeve/plugins/repo/{version}", Version: version);

    [Fact]
    public void The_granted_version_wins_over_a_higher_directory_left_by_a_rollback()
    {
        var candidates = new[] { ManifestAt("2.15.5"), ManifestAt("2.18.0") };

        var picked = PluginLoader.PickInstalledManifest(candidates, installedVersion: "2.15.5");

        picked!.Version.Should().Be("2.15.5",
            "the grant is what the host installed; a higher directory can be the residue of a release " +
            "that deployed, failed its gate and rolled back");
    }

    [Fact]
    public void The_highest_wins_when_no_grant_records_a_version()
    {
        var candidates = new[] { ManifestAt("2.15.5"), ManifestAt("2.18.0") };

        PluginLoader.PickInstalledManifest(candidates, installedVersion: null)!
            .Version.Should().Be("2.18.0");
        PluginLoader.PickInstalledManifest(candidates, installedVersion: "  ")!
            .Version.Should().Be("2.18.0");
    }

    [Fact]
    public void A_downgrade_loads_the_downgraded_version_though_the_higher_dir_survives_it()
    {
        var candidates = new[] { ManifestAt("2.18.0"), ManifestAt("2.15.5") };

        PluginLoader.PickInstalledManifest(candidates, installedVersion: "2.15.5")!
            .Version.Should().Be("2.15.5");
    }

    [Fact]
    public void A_grant_matching_nothing_on_disk_loads_nothing_rather_than_guessing()
    {
        var candidates = new[] { ManifestAt("2.15.5"), ManifestAt("2.18.0") };

        PluginLoader.PickInstalledManifest(candidates, installedVersion: "2.17.0").Should().BeNull();
    }

    [Fact]
    public void A_lone_candidate_is_no_excuse_to_ignore_a_disagreeing_grant()
    {
        PluginLoader.PickInstalledManifest(new[] { ManifestAt("2.15.5") }, installedVersion: "2.18.0")
            .Should().BeNull();

        PluginLoader.PickInstalledManifest(new[] { ManifestAt("2.15.5") }, installedVersion: null)!
            .Version.Should().Be("2.15.5");
    }

    [Fact]
    public void The_directory_name_decides_when_it_disagrees_with_the_manifest_version()
    {
        var candidates = new[]
        {
            new InstalledPluginManifest("matter", "Reeve.Plugins.Matter.dll",
                "/var/lib/reeve/plugins/repo/2.15.5", Version: "2.18.0"),
            new InstalledPluginManifest("matter", "Reeve.Plugins.Matter.dll",
                "/var/lib/reeve/plugins/repo/2.18.0", Version: "2.15.5"),
        };

        PluginLoader.PickInstalledManifest(candidates, installedVersion: "2.15.5")!
            .DirectoryPath.Should().Be("/var/lib/reeve/plugins/repo/2.15.5");
    }

    [Fact]
    public void The_manifest_version_still_matches_when_the_directory_is_not_version_named()
    {
        var candidates = new[]
        {
            new InstalledPluginManifest("matter", "Reeve.Plugins.Matter.dll",
                "/var/lib/reeve/plugins/matter-dev", Version: "2.15.5"),
        };

        PluginLoader.PickInstalledManifest(candidates, installedVersion: "2.15.5")!
            .Version.Should().Be("2.15.5");
    }

    [Fact]
    public void No_candidates_yields_null_rather_than_throwing()
    {
        PluginLoader.PickInstalledManifest(Array.Empty<InstalledPluginManifest>(), "2.15.5").Should().BeNull();
    }

    private static InstalledPluginManifest InstallationOf(string parent, string version)
        => new(PluginTypeId: "matter", DllAssetName: "Reeve.Plugins.Matter.dll",
               DirectoryPath: Path.Combine("/var/lib/reeve/plugins", parent, version), Version: version);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_recorded_installation_wins_at_either_end_of_the_candidate_list(bool recordedFirst)
    {
        var recorded = Guid.NewGuid();
        var recordedCandidate = InstallationOf(recorded.ToString("D"), "1.0.1");
        var others = Enumerable.Range(0, 3).Select(_ => InstallationOf(Guid.NewGuid().ToString("D"), "1.0.1")).ToList();
        var candidates = recordedFirst ? others.Prepend(recordedCandidate) : others.Append(recordedCandidate);

        PluginLoader.PickInstalledManifest(candidates, "1.0.1", recorded).Should().BeSameAs(recordedCandidate);
    }

    [Fact]
    public void The_first_candidate_wins_when_no_installation_is_recorded()
    {
        var first = InstallationOf(Guid.NewGuid().ToString("D"), "1.0.1");
        var second = InstallationOf(Guid.NewGuid().ToString("D"), "1.0.1");

        PluginLoader.PickInstalledManifest([first, second], "1.0.1", null).Should().BeSameAs(first);
    }

    [Fact]
    public void The_first_candidate_wins_when_the_recorded_installation_is_not_among_them()
    {
        var first = InstallationOf(Guid.NewGuid().ToString("D"), "1.0.1");
        var second = InstallationOf(Guid.NewGuid().ToString("D"), "1.0.1");

        PluginLoader.PickInstalledManifest([first, second], "1.0.1", Guid.NewGuid()).Should().BeSameAs(first);
    }

    [Fact]
    public void A_parent_directory_that_is_not_an_installation_id_never_counts_as_the_recorded_one()
    {
        var bundled = InstallationOf("matter-bundled", "1.0.1");
        var recorded = Guid.NewGuid();
        var installed = InstallationOf(recorded.ToString("D"), "1.0.1");

        PluginLoader.PickInstalledManifest([bundled, installed], "1.0.1", recorded).Should().BeSameAs(installed);
        PluginLoader.PickInstalledManifest([installed, bundled], "1.0.1", null).Should().BeSameAs(installed);
        PluginLoader.PickInstalledManifest([bundled], "1.0.1", recorded).Should().BeSameAs(bundled);
    }
}
