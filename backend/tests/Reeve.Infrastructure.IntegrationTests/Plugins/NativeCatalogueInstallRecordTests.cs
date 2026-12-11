using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class NativeCatalogueInstallRecordTests : IDisposable
{
    private const string PoolType = "pool-fixture-json";
    private static readonly Guid RepositoryId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private readonly string _databaseName = "catalogue_records_" + Guid.NewGuid().ToString("N");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-catalogue-records-" + Guid.NewGuid().ToString("N"));
    private readonly string _installRoot = Path.Combine(Path.GetTempPath(), "reeve-catalogue-install-" + Guid.NewGuid().ToString("N"));

    public NativeCatalogueInstallRecordTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        if (Directory.Exists(_installRoot))
            Directory.Delete(_installRoot, recursive: true);
    }

    private static string Install(string directory, string version)
    {
        var source = PoolFixtureAssemblies.PathOf("PluginForPool");
        Directory.CreateDirectory(directory);
        File.Copy(source, Path.Combine(directory, Path.GetFileName(source)), overwrite: true);
        DeclaredManifests.Write(directory, source, PoolType, version);
        return directory;
    }

    private IServiceScopeFactory Scopes() => new ServiceCollection()
        .AddDbContext<ReeveDbContext>(options => options
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(_databaseName))
            .UseTimescaleDb())
        .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    private (InstalledPluginFiles Loader, NativePluginCatalogue Catalogue) Over(PluginsOptions options)
    {
        var scopes = Scopes();
        var loader = new InstalledPluginFiles(
            NullLogger<InstalledPluginFiles>.Instance, scopes, Options.Create(options), HostRuntimeVersion.Current, new DatabaseTrustedKeysSource(scopes));
        return (loader, new NativePluginCatalogue(loader, NullLogger<InstalledPluginFiles>.Instance, HostRuntimeVersion.Current, options));
    }

    private NativeCatalogueScan Scan(PluginsOptions options)
    {
        var (loader, catalogue) = Over(options);
        var inputs = NativePluginBootReader.CatalogueInputs(loader.ReadInstalledPinsByTypeId());
        return catalogue.Scan(inputs.Versions, inputs.Installations);
    }

    [Fact]
    public async Task The_installation_record_wins_over_a_grant_that_disagrees()
    {
        Install(Path.Combine(_root, PoolType, "1.0.0"), "1.0.0");
        Install(Path.Combine(_root, PoolType, "2.0.0"), "2.0.0");
        await using var db = await TestDbContextFactory.CreateAsync(_databaseName);
        db.PluginInstallations.Add(new PluginInstallation(RepositoryId, PoolType, "1.0.0", Guid.NewGuid(), DateTimeOffset.UtcNow));
        db.PluginGrants.Add(new PluginGrant(Guid.NewGuid(), PoolType, [], [], [], DateTimeOffset.UtcNow, installedVersion: "2.0.0"));
        await db.SaveChangesAsync();

        var scan = Scan(new PluginsOptions { PluginsDirectory = _root });

        scan.Entries.Should().ContainSingle().Which.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task The_recomputed_verdict_is_written_back_onto_the_installation_record()
    {
        var directory = Install(Path.Combine(_root, RepositoryId.ToString("D"), "1.0.0"), "1.0.0");
        Directory.Exists(directory).Should().BeTrue();
        await using (var db = await TestDbContextFactory.CreateAsync(_databaseName))
        {
            db.PluginRepositories.Add(new PluginRepository(
                RepositoryId, "registry.example/acme", "Acme", null, true, PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), RepositoryId, "1.0.0", DateTimeOffset.UnixEpoch,
                $$"""{"pluginTypeId":"{{PoolType}}","version":"1.0.0","minSdkVersion":"{{DeclaredManifests.MinSdkVersion}}","dllAssetName":"PluginForPool.dll"}""",
                "registry.example/acme:1.0.0", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
            db.PluginInstallations.Add(new PluginInstallation(RepositoryId, PoolType, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
            await db.SaveChangesAsync();
        }

        Scan(new PluginsOptions { PluginsDirectory = _root }).Entries.Should().ContainSingle();

        await Spin.UntilAsync(
            async () =>
            {
                await using var read = TestDbContextFactory.Create(_databaseName, ensureFresh: false);
                return (await read.PluginInstallations.AsNoTracking().SingleAsync()).SignatureStatus != SignatureStatus.Unknown;
            },
            because: "the verdict recomputed by the scan is written back onto the installation record");
        await using var final = TestDbContextFactory.Create(_databaseName, ensureFresh: false);
        (await final.PluginInstallations.AsNoTracking().SingleAsync()).SignatureStatus.Should().Be(SignatureStatus.Unsigned);
    }
}
