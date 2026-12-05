using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Catalogue;

public sealed class InstalledSigningRecordTests : IDisposable
{
    private const string PoolType = "pool-fixture-json";
    private static readonly Guid RepositoryId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherRepositoryId = Guid.Parse("66666666-7777-8888-9999-000000000000");

    private readonly string root = Path.Combine(Path.GetTempPath(), "signing-record-" + Guid.NewGuid().ToString("N"));
    private readonly string database = "signing-record-" + Guid.NewGuid().ToString("N");
    private readonly IServiceScopeFactory scopes;

    public InstalledSigningRecordTests()
    {
        Directory.CreateDirectory(root);
        scopes = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database))
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private PluginLoader Loader(PluginsOptions? options = null) => new(
        NullLogger<PluginLoader>.Instance, scopes, Options.Create(options ?? new PluginsOptions { PluginsDirectory = root }),
        Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(), HostRuntimeVersion.Current, new DatabaseTrustedKeysSource(scopes));

    private ReeveDbContext Open() => scopes.CreateScope().ServiceProvider.GetRequiredService<ReeveDbContext>();

    [Fact]
    public async Task A_padded_and_an_unpadded_row_of_one_type_give_the_signing_map_the_newest_record()
    {
        await using var db = Open();
        var now = DateTimeOffset.UnixEpoch.AddDays(30);
        foreach (var (repository, name) in new[] { (RepositoryId, "repo-new"), (OtherRepositoryId, "repo-old") })
        {
            db.PluginRepositories.Add(new PluginRepository(
                repository, name, name, null, true, PluginRepositoryProvider.GitHub, Guid.NewGuid(), now));
        }

        const string manifest = """{"pluginTypeId":"acme","dllAssetName":"Reeve.Plugins.Acme.dll"}""";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), RepositoryId, "2.0.0", now, manifest, "https://example.test/2", new string('a', 64), false, now));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), OtherRepositoryId, "1.0.0", now, manifest, "https://example.test/1", new string('b', 64), false, now));
        var newer = new PluginInstallation(RepositoryId, "acme", "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddDays(2));
        typeof(PluginInstallation).GetProperty(nameof(PluginInstallation.PluginTypeId))!.SetValue(newer, "acme ");
        db.PluginInstallations.Add(newer);
        db.PluginInstallations.Add(new PluginInstallation(OtherRepositoryId, "acme", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var signing = Loader().LoadSigningInfo(root);

        signing.Should().ContainKey("reeve.plugins.acme.dll").WhoseValue.InstallationId.Should().Be(newer.Id);
    }

    [Fact]
    public async Task The_recomputed_verdict_is_written_back_onto_the_installation_record()
    {
        var directory = Path.Combine(root, RepositoryId.ToString("D"), "1.0.0");
        var source = PoolFixtureAssemblies.PathOf("PluginForPool");
        DeclaredManifests.Write(directory, source, PoolType);
        File.Copy(source, Path.Combine(directory, "PluginForPool.dll"));
        await using (var db = Open())
        {
            db.PluginRepositories.Add(new PluginRepository(
                RepositoryId, "registry.example/acme", "Acme", null, true, PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), RepositoryId, "1.0.0", DateTimeOffset.UnixEpoch,
                $$"""{"pluginTypeId":"{{PoolType}}","version":"1.0.0","dllAssetName":"PluginForPool.dll"}""",
                "registry.example/acme:1.0.0", new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch));
            db.PluginInstallations.Add(new PluginInstallation(RepositoryId, PoolType, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
            await db.SaveChangesAsync();
        }

        var options = new PluginsOptions { PluginsDirectory = root };
        var loader = Loader(options);
        var catalogue = new NativePluginCatalogue(loader, NullLogger<PluginLoader>.Instance, HostRuntimeVersion.Current, options);

        catalogue.Scan(new Dictionary<string, string?> { [PoolType] = "1.0.0" }).Entries.Should().ContainSingle();

        await Spin.UntilAsync(
            () =>
            {
                using var scope = scopes.CreateScope();
                return scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstallations.AsNoTracking()
                    .Single().SignatureStatus != SignatureStatus.Unknown;
            },
            because: "the verdict recomputed by the scan is written back onto the installation record");
        using var read = scopes.CreateScope();
        read.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstallations.AsNoTracking().Single().SignatureStatus
            .Should().Be(SignatureStatus.Unsigned, "no key is configured for this repository, and that verdict belongs on the artifact's own record");
    }
}
