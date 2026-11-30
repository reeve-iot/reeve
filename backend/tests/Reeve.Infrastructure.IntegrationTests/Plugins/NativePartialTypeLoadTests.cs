using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class NativePartialTypeLoadTests : IDisposable
{
    private const string TypeId = "partial-type-load";
    private const string Version = "2.0.0";
    private static readonly Guid RepositoryId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-partial-type-load-" + Guid.NewGuid().ToString("N"));
    private readonly string _databaseName = "partial_type_load_" + Guid.NewGuid().ToString("N");
    private ReeveDbContext? _db;

    public void Dispose()
    {
        _db?.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Boot_loads_the_parts_of_a_partial_type_load_whose_types_loaded()
    {
        Stage();
        var (loader, ledger) = BootWith(Version, TypeId);

        var (factories, _, _, alertSubscribers, triggers, _) = loader.Load(new[] { _root }, ledger);

        factories.Should().ContainKey(TypeId);
        alertSubscribers.Should().HaveCount(1);
        triggers.Should().BeEmpty();
        ledger.BootOnlyPartsOf(TypeId)!.TryGetVersion(BootOnlyPartKinds.AlertSubscribers, out var subscribersVersion).Should().BeTrue();
        subscribersVersion.Should().Be(Version);
        ledger.Occurrences.Should().NotContain(o => o.Reason.Contains("plugin code threw"));
    }

    [Fact]
    public void After_a_boot_of_a_partial_type_load_its_version_has_no_parts_pending()
    {
        var dir = Stage();
        var (bootLoader, ledger) = BootWith(Version, TypeId);
        bootLoader.Load([_root], ledger);

        var (hotLoader, _) = BootWith(Version, TypeId);
        var load = HotLoad(hotLoader, dir);

        BootOnlyPartsFunction.Decide(load.BootOnlyParts, ledger.BootOnlyPartsOf(TypeId), Version).Pending
            .Should().BeFalse();
    }

    [Fact]
    public void Boot_records_a_partial_type_load_as_a_fault_of_its_version_and_keeps_the_parts_that_loaded()
    {
        Stage();
        var (loader, ledger) = BootWith(Version, TypeId);

        var (_, _, _, alertSubscribers, _, _) = loader.Load(new[] { _root }, ledger);

        ledger.Occurrences.Should().HaveCount(1);
        ledger.Occurrences[0].PluginTypeId.Should().Be(TypeId);
        ledger.Occurrences[0].Version.Should().Be(Version);
        alertSubscribers.Should().HaveCount(1);
    }

    private static PluginLoader.NativeFactoryLoadResult HotLoad(PluginLoader loader, string dir) =>
        loader.LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!);

    private (PluginLoader Loader, NativeBootLedger Ledger) BootWith(
        string? installedVersion, string pinnedTypeId, ILogger<PluginLoader>? logger = null)
    {
        var db = _db ??= TestDbContextFactory.Create(_databaseName);
        if (installedVersion is not null && !db.PluginInstallations.Any(i => i.PluginTypeId == pinnedTypeId))
        {
            db.PluginInstallations.Add(new PluginInstallation(
                RepositoryId, pinnedTypeId, installedVersion, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
            db.SaveChanges();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options =>
            options.UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(_databaseName)).UseTimescaleDb());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var loader = new PluginLoader(
            logger ?? NullLogger<PluginLoader>.Instance, scopeFactory,
            Options.Create(new PluginsOptions()), Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(scopeFactory));

        return (loader, new NativeBootLedger());
    }

    private static string FixtureOutputDir(string fixture)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", config, TestBuildOutput.FixtureTargetFramework));
    }

    private string CopyFixtureTo(string fixture, string directoryVersion)
    {
        var built = FixtureOutputDir(fixture);
        Directory.Exists(built).Should().BeTrue($"the fixture '{fixture}' must be built before this suite runs");
        var dir = Path.Combine(_root, RepositoryId.ToString("D"), directoryVersion);
        Directory.CreateDirectory(dir);
        foreach (var dll in Directory.GetFiles(built, "*.dll"))
            File.Copy(dll, Path.Combine(dir, Path.GetFileName(dll)), overwrite: true);
        return dir;
    }

    private string Stage(string version = Version)
    {
        var dir = CopyFixtureTo("PluginWithPartialTypeLoad", version);
        var missing = Path.Combine(dir, "PluginWithPartialTypeLoad.Missing.dll");
        if (File.Exists(missing))
            File.Delete(missing);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{TypeId}}",
              "version": "{{version}}",
              "displayName": "Partial Type Load",
              "loader": "native",
              "dllAssetName": "PluginWithPartialTypeLoad.dll"
            }
            """);
        return dir;
    }
}
