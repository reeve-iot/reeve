using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class InstalledManifestSelectionTests : IDisposable
{
    private const string TypeId = "pool-fixture";

    private readonly string root = Path.Combine(Path.GetTempPath(), "selection-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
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
    public void The_boot_reader_prefers_the_recorded_installation_when_the_record_spells_the_type_id_in_another_case()
    {
        var recorded = Guid.NewGuid();
        foreach (var _ in Enumerable.Range(0, 8))
            PackedInstalls.Stage(BundledRoot, Guid.NewGuid(), "1.0.1", "PluginForPool", "PluginForPool.dll", TypeId);
        PackedInstalls.Stage(BundledRoot, recorded, "1.0.1", "PluginForPool", "PluginForPool.dll", TypeId);
        var options = new PluginsOptions { PluginsDirectory = BundledRoot };
        var records = EmptyInstallRecords.Scopes(TypeId.ToUpperInvariant(), "1.0.1", recorded);
        var loader = new PluginLoader(
            NullLogger<PluginLoader>.Instance, records, Microsoft.Extensions.Options.Options.Create(options),
            Microsoft.Extensions.Options.Options.Create(new PluginOAuthOptions()),
            TestTypeRegistry.Create(), Reeve.Application.Versioning.HostRuntimeVersion.Current, new DatabaseTrustedKeysSource(records));
        var catalogue = new NativePluginCatalogue(
            loader, NullLogger<PluginLoader>.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, options);
        var replicas = Substitute.For<IPoolReplicas>();
        var factories = PooledFactories.FactoriesOver(replicas, new PoolCalls(() => replicas), new PooledBindings(), TimeProvider.System, options);

        var boot = NativePluginBootReader.Read(options, loader, catalogue, factories, new NativeBootLedger(), NullLogger.Instance);

        boot.Factories[TypeId].Should().BeOfType<PooledPluginFactory>().Which.AssemblyPath
            .Should().Be(Path.Combine(BundledRoot, recorded.ToString("D"), "1.0.1", TestBuildOutput.FixtureTargetFramework, "PluginForPool.dll"));
    }
}
