using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class InstalledManifestSelectionTests : IDisposable
{
    private const string TypeId = "pool-fixture";

    private readonly string root = Path.Combine(Path.GetTempPath(), "selection-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private string BundledRoot => Path.Combine(root, "bundled");

    private string InstallRoot => Path.Combine(root, "install");

    private PluginsOptions Options => new() { PluginsDirectory = BundledRoot, CustomPluginsDirectory = InstallRoot };

    private static PluginAssemblyPathSelection Resolve(PluginsOptions options, Microsoft.Extensions.DependencyInjection.IServiceScopeFactory records) =>
        new InstalledAssemblyPaths(
            Microsoft.Extensions.Options.Options.Create(options), records, Reeve.Application.Versioning.HostRuntimeVersion.Current,
            NullLogger<InstalledAssemblyPaths>.Instance).Resolve(TypeId);

    [Fact]
    public void Without_an_install_record_boot_and_the_resolver_both_leave_an_unrecorded_install_root_directory_out_and_only_boot_removes_it()
    {
        var bundled = PackedInstalls.Stage(BundledRoot, Guid.NewGuid(), "1.0.0", "PluginForPool", "PluginForPool.dll", TypeId);
        var leftover = PackedInstalls.Stage(InstallRoot, Guid.NewGuid(), "1.1.0", "PluginForPool", "PluginForPool.dll", TypeId);
        var leftoverDirectory = Path.GetDirectoryName(Path.GetDirectoryName(leftover))!;

        var resolved = Resolve(Options, EmptyInstallRecords.Scopes());

        resolved.Should().BeOfType<PluginAssemblyPathSelection.Resolved>().Which.Path.Should().Be(bundled);
        Directory.Exists(leftoverDirectory).Should().BeTrue("the resolver answers and deletes nothing");

        var booted = NativeCatalogues.Over(Options).Scan(new Dictionary<string, string?>()).Entries
            .Should().ContainSingle().Subject;
        Path.Combine(booted.DirectoryPath, TestBuildOutput.FixtureTargetFramework, "PluginForPool.dll").Should().Be(bundled);
        Directory.Exists(leftoverDirectory).Should().BeFalse("boot acts on the unrecorded directory");
    }

    [Fact]
    public void An_empty_candidate_list_with_a_pin_is_answered_as_the_pinned_version_missing_and_not_as_an_unrecorded_install()
    {
        var choice = InstalledManifestSelection.Choose([], "1.0.0", null, InstallRoot, _ => throw new InvalidOperationException("nothing is resolved"));

        choice.Outcome.Should().Be(InstalledManifestOutcome.PinnedVersionMissing);
        choice.Code.Should().Be(NativePluginRefusals.PinnedVersionMissing);
        choice.Unrecorded.Should().BeEmpty();
    }

    [Fact]
    public void An_empty_candidate_list_without_a_pin_is_answered_as_the_assembly_missing()
    {
        var choice = InstalledManifestSelection.Choose([], null, null, InstallRoot, _ => throw new InvalidOperationException("nothing is resolved"));

        choice.Outcome.Should().Be(InstalledManifestOutcome.NoInstalledVersion);
        choice.Code.Should().Be(NativePluginRefusals.AssemblyMissing);
        choice.Unrecorded.Should().BeEmpty();
    }

    [Fact]
    public void A_recorded_installation_whose_entry_is_missing_is_refused_on_both_roads_and_no_other_directory_runs_in_its_place()
    {
        var recorded = Guid.NewGuid();
        var damaged = PackedInstalls.Stage(InstallRoot, recorded, "1.0.1", "PluginForPool", "PluginForPool.dll", TypeId);
        PackedInstalls.Stage(InstallRoot, Guid.NewGuid(), "1.0.1", "PluginForPool", "PluginForPool.dll", TypeId);
        File.Delete(damaged);
        var records = EmptyInstallRecords.Scopes(TypeId, "1.0.1", recorded);

        var resolved = Resolve(Options, records);
        var scan = NativeCatalogues.Over(Options, records)
            .Scan(new Dictionary<string, string?> { [TypeId] = "1.0.1" }, new Dictionary<string, Guid> { [TypeId] = recorded });

        resolved.Should().NotBeOfType<PluginAssemblyPathSelection.Resolved>();
        scan.Entries.Should().BeEmpty();
        scan.Refusals.Should().ContainSingle().Which.Code.Should().Be(NativePluginRefusals.EntryDllMissing);
    }

    [Fact]
    public void The_pins_the_boot_reader_hands_the_catalogue_are_found_in_any_case_and_pick_the_recorded_installation_whatever_the_scan_order()
    {
        var recorded = Guid.NewGuid();
        PackedInstalls.Stage(BundledRoot, recorded, "1.0.1", "PluginForPool", "PluginForPool.dll", TypeId);
        PackedInstalls.Stage(BundledRoot, Guid.NewGuid(), "1.0.1", "PluginForPool", "PluginForPool.dll", TypeId);
        var candidates = InstalledPluginManifest.ScanInstallRoot(BundledRoot, _ => { })
            .OrderBy(manifest => manifest.DirectoryPath.Contains(recorded.ToString("D"), StringComparison.Ordinal) ? 1 : 0)
            .ToList();
        var pins = new Dictionary<string, InstalledPluginFiles.InstalledPin>(StringComparer.Ordinal)
        {
            [TypeId.ToUpperInvariant()] = new("1.0.1", recorded),
        };

        var inputs = NativePluginBootReader.CatalogueInputs(pins);
        var choice = InstalledManifestSelection.Choose(
            candidates,
            inputs.Versions.GetValueOrDefault(TypeId),
            inputs.Installations.TryGetValue(TypeId, out var installationId) ? installationId : null,
            null,
            manifest => manifest.ResolveEntry(Reeve.Application.Versioning.HostRuntimeVersion.Current));

        candidates[0].DirectoryPath.Should().NotContain(recorded.ToString("D"), "the unrecorded installation is scanned first");
        choice.Winner!.DirectoryPath.Should().Contain(recorded.ToString("D"));
    }
}
