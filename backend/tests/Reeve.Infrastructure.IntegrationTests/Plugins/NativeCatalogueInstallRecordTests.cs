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
    private static readonly Guid OtherRepositoryId = Guid.Parse("66666666-7777-8888-9999-000000000000");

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

    private static void Pad(ReeveDbContext db, PluginInstallation installation, string pluginTypeId) =>
        db.Entry(installation).Property(row => row.PluginTypeId).CurrentValue = pluginTypeId;

    [Fact]
    public async Task A_padded_installation_row_pins_its_type_and_does_not_wipe_the_pin_of_another()
    {
        Install(Path.Combine(_root, PoolType, "1.0.0"), "1.0.0");
        Install(Path.Combine(_root, PoolType, "2.0.0"), "2.0.0");
        await using var db = await TestDbContextFactory.CreateAsync(_databaseName);
        var pinned = new PluginInstallation(RepositoryId, PoolType, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        var unrelated = new PluginInstallation(RepositoryId, "widget", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.PluginInstallations.AddRange(pinned, unrelated);
        Pad(db, pinned, PoolType + " ");
        Pad(db, unrelated, " widget ");
        await db.SaveChangesAsync();

        var scan = Scan(new PluginsOptions { PluginsDirectory = _root });

        scan.Entries.Should().ContainSingle().Which.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_padded_and_an_unpadded_row_of_one_type_are_one_type_and_resolve_to_the_newest()
    {
        Install(Path.Combine(_root, PoolType, "1.0.0"), "1.0.0");
        Install(Path.Combine(_root, PoolType, "2.0.0"), "2.0.0");
        await using var db = await TestDbContextFactory.CreateAsync(_databaseName);
        db.PluginInstallations.Add(new PluginInstallation(RepositoryId, PoolType, "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddDays(2)));
        await db.SaveChangesAsync();
        var older = new PluginInstallation(OtherRepositoryId, PoolType, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.PluginInstallations.Add(older);
        Pad(db, older, PoolType + " ");
        await db.SaveChangesAsync();

        var scan = Scan(new PluginsOptions { PluginsDirectory = _root });

        scan.Entries.Should().ContainSingle("two rows of one type are one type").Which.Version.Should().Be("2.0.0");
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
    public async Task A_record_stored_with_padding_still_counts_as_a_record_of_a_type_under_the_install_root()
    {
        var bundled = Path.Combine(_root, "bundled");
        Directory.CreateDirectory(bundled);
        var directory = Install(Path.Combine(_installRoot, Guid.NewGuid().ToString("D"), "1.0.0"), "1.0.0");
        await using var db = await TestDbContextFactory.CreateAsync(_databaseName);
        var record = new PluginInstallation(RepositoryId, PoolType, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.PluginInstallations.Add(record);
        Pad(db, record, PoolType + " ");
        await db.SaveChangesAsync();

        var scan = Scan(new PluginsOptions { PluginsDirectory = bundled, CustomPluginsDirectory = _installRoot });

        Directory.Exists(directory).Should().BeTrue("PluginInstallationPrecedence.Pick matches this row for the type");
        scan.Refusals.Should().BeEmpty("the padded row is the record, not a missing one");
        scan.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task A_padded_and_an_unpadded_row_of_one_type_give_the_signing_map_the_newest_record()
    {
        await using var db = await TestDbContextFactory.CreateAsync(_databaseName);
        var now = DateTimeOffset.UnixEpoch.AddDays(30);
        foreach (var (repository, name) in new[] { (RepositoryId, "repo-new"), (OtherRepositoryId, "repo-old") })
        {
            db.PluginRepositories.Add(new PluginRepository(
                repository, name, name, null, true, PluginRepositoryProvider.GitHub, Guid.NewGuid(), now));
        }

        await db.SaveChangesAsync();
        const string manifest = """{"pluginTypeId":"acme","minSdkVersion":"1.0.0","dllAssetName":"Reeve.Plugins.Acme.dll"}""";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), RepositoryId, "2.0.0", now, manifest, "https://example.test/2", new string('a', 64), false, now));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), OtherRepositoryId, "1.0.0", now, manifest, "https://example.test/1", new string('b', 64), false, now));
        var newer = new PluginInstallation(RepositoryId, "acme", "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddDays(2));
        db.PluginInstallations.Add(newer);
        Pad(db, newer, "acme ");
        await db.SaveChangesAsync();
        db.PluginInstallations.Add(new PluginInstallation(OtherRepositoryId, "acme", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var signing = Over(new PluginsOptions { PluginsDirectory = _root }).Loader.LoadSigningInfo(_root);

        signing.Should().ContainKey("reeve.plugins.acme.dll").WhoseValue.InstallationId.Should().Be(newer.Id);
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
