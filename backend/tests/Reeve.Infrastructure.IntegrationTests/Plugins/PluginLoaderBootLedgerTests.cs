using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginLoaderBootLedgerTests : IDisposable
{
    private const string TypeId = "duplicate-id";
    private const string ThrowingTypeId = "throwing-factory";
    private static readonly Guid RepositoryId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-loader-ledger-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static string FixtureOutputDir(string fixture = "PluginWithDuplicateId")
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", config, TestBuildOutput.FixtureTargetFramework));
    }

    private void Install(string directoryVersion, string manifestVersion, string manifestTypeId = TypeId)
    {
        var dir = CopyFixtureTo("PluginWithDuplicateId", directoryVersion);
        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{manifestTypeId}}",
              "version": "{{manifestVersion}}",
              "displayName": "Duplicate",
              "dllAssetName": "PluginWithDuplicateId.dll",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
    }

    private void InstallThrowingFactory(string directoryVersion, string manifestVersion)
    {
        var dir = CopyFixtureTo("PluginWithThrowingFactory", directoryVersion);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{ThrowingTypeId}}",
              "version": "{{manifestVersion}}",
              "displayName": "Throwing",
              "dllAssetName": "PluginWithThrowingFactory.dll"
            }
            """);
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

    private static async Task<PluginLoader> BootWithAsync(string? installedVersion, string pinnedTypeId)
    {
        var databaseName = "loader_ledger_" + Guid.NewGuid().ToString("N");
        await using (var db = await TestDbContextFactory.CreateAsync(databaseName))
        {
            if (installedVersion is not null)
            {
                db.PluginInstallations.Add(new PluginInstallation(
                    RepositoryId, pinnedTypeId, installedVersion, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
                await db.SaveChangesAsync();
            }
        }

        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(databaseName))
            .UseTimescaleDb());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        return new PluginLoader(
            NullLogger<PluginLoader>.Instance, scopeFactory,
            Options.Create(new PluginsOptions()), Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(scopeFactory));
    }

    private async Task<NativeBootLedger> LoadWithAsync(string? installedVersion, string pinnedTypeId = TypeId)
    {
        var loader = await BootWithAsync(installedVersion, pinnedTypeId);
        var ledger = new NativeBootLedger();
        var (factories, _, _, _, _, _) = loader.Load(new[] { _root }, ledger);
        factories.Should().ContainKey(TypeId, "the fixture must load for the ledger to mean anything");
        return ledger;
    }

    [Fact]
    public async Task A_pinned_factory_is_recorded_at_the_installations_version()
    {
        Install(directoryVersion: "1.4.0", manifestVersion: "9.9.9");

        var ledger = await LoadWithAsync(installedVersion: "1.4.0");

        ledger.FactoryVersions.Should().Contain(TypeId, "1.4.0");
    }

    [Fact]
    public async Task An_unpinned_factory_is_recorded_at_no_version_whatever_its_directory_says()
    {
        Install(directoryVersion: "1.4.0", manifestVersion: "1.4.0");

        var ledger = await LoadWithAsync(installedVersion: null);

        ledger.FactoryVersions.Should().ContainKey(TypeId);
        ledger.FactoryVersions[TypeId].Should().BeNull();
    }

    [Fact]
    public async Task A_factory_that_throws_while_it_is_loaded_is_recorded_at_the_installations_version()
    {
        InstallThrowingFactory(directoryVersion: "1.4.0", manifestVersion: "9.9.9");

        var loader = await BootWithAsync(installedVersion: "1.4.0", pinnedTypeId: ThrowingTypeId);
        var ledger = new NativeBootLedger();
        loader.Load(new[] { _root }, ledger);

        var occurrence = ledger.Occurrences.Should().ContainSingle().Subject;
        occurrence.PluginTypeId.Should().Be(ThrowingTypeId);
        occurrence.Version.Should().Be("1.4.0", "the installation pins the artifact, not its manifest");
        occurrence.Reason.Should().StartWith("plugin code threw:");
    }

    [Fact]
    public async Task A_factory_that_declares_another_id_than_its_manifest_gets_no_pin()
    {
        Install(directoryVersion: "1.4.0", manifestVersion: "1.4.0", manifestTypeId: "other-id");

        var ledger = await LoadWithAsync(installedVersion: "1.4.0", pinnedTypeId: "other-id");

        ledger.FactoryVersions[TypeId].Should().BeNull("the pin selected other-id's artifact, not duplicate-id's");
    }
}
