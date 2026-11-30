using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class ModuleSwapCoordinatorCommitTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
    private const string ModuleId = "zwave";

    [Fact]
    public async Task A_source_key_that_is_not_a_repository_id_refuses_the_commit()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();

        var act = () => Coordinator(scopes).CommitAsync("bundled", ModuleId, "1.1.0", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        scopes.DidNotReceive().CreateScope();
    }

    [Fact]
    public async Task A_commit_without_a_release_row_is_refused_and_writes_nothing()
    {
        var repository = Guid.NewGuid();
        var (scopes, root) = Database();
        await Seed(root, db =>
        {
            db.PluginGrants.Add(new PluginGrant(repository, ModuleId, [], [], [], Now, installedVersion: "1.0.0"));
            db.PluginInstallations.Add(new PluginInstallation(repository, ModuleId, "1.0.0", Guid.NewGuid(), Now));
        });

        var act = () => Coordinator(scopes).CommitAsync(repository.ToString("D"), ModuleId, "1.1.0", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await Rows(root)).Should().ContainSingle().Which.InstalledVersion.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_commit_against_a_release_row_without_a_valid_digest_is_refused_and_writes_nothing()
    {
        var repository = Guid.NewGuid();
        var (scopes, root) = Database();
        await Seed(root, db =>
        {
            db.PluginGrants.Add(new PluginGrant(repository, ModuleId, [], [], [], Now, installedVersion: "1.0.0"));
            db.PluginInstallations.Add(new PluginInstallation(repository, ModuleId, "1.0.0", Guid.NewGuid(), Now));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repository, "1.1.0", Now, "{}", "registry.example/zwave:1.1.0",
                "not-a-digest", isYanked: false, Now));
        });

        var act = () => Coordinator(scopes).CommitAsync(repository.ToString("D"), ModuleId, "1.1.0", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        var row = (await Rows(root)).Should().ContainSingle().Subject;
        row.InstalledVersion.Should().Be("1.0.0");
        row.ArtifactSha256.Should().BeNull();
    }

    [Fact]
    public async Task The_commit_stores_the_release_digest_and_manifest_on_the_installation()
    {
        var repository = Guid.NewGuid();
        var (scopes, root) = Database();
        await Seed(root, db => db.PluginGrants.Add(new PluginGrant(repository, ModuleId, [], [], [], Now)));

        await Commit(scopes, root, repository, "1.1.0");

        var row = (await Rows(root)).Should().ContainSingle().Subject;
        row.ArtifactSha256.Should().Be(new string('1', 64));
        row.ArtifactManifestJson.Should().Be("{}");
    }

    [Fact]
    public async Task A_late_commit_from_the_replaced_repository_is_refused_and_deletes_nothing()
    {
        var oldRepository = Guid.NewGuid();
        var newRepository = Guid.NewGuid();
        var (scopes, root) = Database();
        await Seed(root, db =>
        {
            db.PluginGrants.Add(new PluginGrant(oldRepository, ModuleId, [], [], [], Now, installedVersion: "1.0.0"));
            db.PluginInstallations.Add(new PluginInstallation(oldRepository, ModuleId, "1.0.0", Guid.NewGuid(), Now));
            db.PluginGrants.Add(new PluginGrant(newRepository, ModuleId, [], [], [], Now));
        });
        await Commit(scopes, root, newRepository, "2.0.0");

        await Commit(scopes, root, oldRepository, "1.1.0");

        (await Rows(root)).Should().ContainSingle().Which.Should().Match<PluginInstallation>(
            row => row.RepositoryId == newRepository && row.InstalledVersion == "2.0.0");
    }

    [Fact]
    public async Task Switching_back_to_an_earlier_repository_commits()
    {
        var oldRepository = Guid.NewGuid();
        var newRepository = Guid.NewGuid();
        var (scopes, root) = Database();
        await Seed(root, db =>
        {
            db.PluginGrants.Add(new PluginGrant(oldRepository, ModuleId, [], [], [], Now, installedVersion: "1.0.0"));
            db.PluginInstallations.Add(new PluginInstallation(oldRepository, ModuleId, "1.0.0", Guid.NewGuid(), Now));
            db.PluginGrants.Add(new PluginGrant(newRepository, ModuleId, [], [], [], Now));
        });
        await Commit(scopes, root, newRepository, "2.0.0");
        await Seed(root, db => db.PluginGrants.Add(new PluginGrant(oldRepository, ModuleId, [], [], [], Now)));

        await Commit(scopes, root, oldRepository, "1.2.0");

        (await Rows(root)).Should().ContainSingle().Which.Should().Match<PluginInstallation>(
            row => row.RepositoryId == oldRepository && row.InstalledVersion == "1.2.0");
    }

    [Fact]
    public async Task A_normal_update_of_the_current_source_commits()
    {
        var repository = Guid.NewGuid();
        var (scopes, root) = Database();
        await Seed(root, db =>
        {
            db.PluginGrants.Add(new PluginGrant(repository, ModuleId, [], [], [], Now, installedVersion: "1.0.0"));
            db.PluginInstallations.Add(new PluginInstallation(repository, ModuleId, "1.0.0", Guid.NewGuid(), Now));
        });

        await Commit(scopes, root, repository, "1.1.0");

        (await Rows(root)).Should().ContainSingle().Which.InstalledVersion.Should().Be("1.1.0");
    }

    [Fact]
    public async Task The_commit_that_switches_the_source_removes_the_old_repositorys_grant_and_row()
    {
        var oldRepository = Guid.NewGuid();
        var newRepository = Guid.NewGuid();
        var (scopes, root) = Database();
        await Seed(root, db =>
        {
            db.PluginGrants.Add(new PluginGrant(oldRepository, ModuleId, [], [], [], Now, installedVersion: "1.0.0"));
            db.PluginInstallations.Add(new PluginInstallation(oldRepository, ModuleId, "1.0.0", Guid.NewGuid(), Now));
            db.PluginGrants.Add(new PluginGrant(newRepository, ModuleId, [], [], [], Now));
        });

        await Commit(scopes, root, newRepository, "2.0.0");

        await using var check = root.CreateAsyncScope();
        var grants = await check.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginGrants.AsNoTracking().ToListAsync();
        grants.Should().ContainSingle().Which.RepositoryId.Should().Be(newRepository);
        (await Rows(root)).Should().ContainSingle().Which.RepositoryId.Should().Be(newRepository);
    }

    private static async Task Commit(IServiceScopeFactory scopes, ServiceProvider root, Guid repositoryId, string version)
    {
        await Seed(root, db => db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repositoryId, version, Now, "{}", "registry.example/zwave:" + version,
            new string('1', 64), isYanked: false, Now)));
        await Coordinator(scopes).CommitAsync(repositoryId.ToString("D"), ModuleId, version, CancellationToken.None);
    }

    private static async Task Seed(ServiceProvider root, Action<ReeveDbContext> seed)
    {
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        seed(db);
        await db.SaveChangesAsync();
    }

    private static async Task<List<PluginInstallation>> Rows(ServiceProvider root)
    {
        await using var scope = root.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstallations.AsNoTracking().ToListAsync();
    }

    private static (IServiceScopeFactory Scopes, ServiceProvider Root) Database()
    {
        var name = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(name));
        var root = services.BuildServiceProvider();
        return (root.GetRequiredService<IServiceScopeFactory>(), root);
    }

    private static ModuleSwapCoordinator Coordinator(IServiceScopeFactory scopes)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("leader-1");
        return new ModuleSwapCoordinator(
            new FakeClusterBus(),
            identity,
            Substitute.For<IModuleSwapReporter>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateWalkTrigger>(),
            new FixedClock(),
            scopes,
            NullLogger<ModuleSwapCoordinator>.Instance,
            Substitute.For<IPluginRollCensus>(), Substitute.For<IOwnershipCoordinationMode>());
    }

    private sealed class FixedClock : ISystemClock, IWorkloadClock
    {
        public DateTimeOffset UtcNow => Now;
    }
}
