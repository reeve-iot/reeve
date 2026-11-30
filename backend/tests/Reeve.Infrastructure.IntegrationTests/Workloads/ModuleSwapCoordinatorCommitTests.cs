using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class ModuleSwapCoordinatorCommitTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
    private const string ModuleId = "zwave";

    private const string TargetLayerDigest = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string DecoyLayerDigest = "2222222222222222222222222222222222222222222222222222222222222222";
    private const string ManifestInnerDigest = "3333333333333333333333333333333333333333333333333333333333333333";
    private const string StaleDigest = "4444444444444444444444444444444444444444444444444444444444444444";

    [Fact]
    public async Task The_commit_moves_the_grant_and_the_installation_record_to_the_target()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var grant = NewGrant(installedVersion: "1.0.0");
        db.PluginGrants.Add(grant);
        db.PluginInstallations.Add(new PluginInstallation(grant.RepositoryId, ModuleId, "1.0.0", Guid.NewGuid(), Now));
        await db.SaveAllAsync();

        await Commit(db, grant.RepositoryId, "1.1.0");

        (await db.PluginGrants.SingleAsync()).InstalledVersion.Should().Be("1.1.0");
        (await db.PluginInstallations.SingleAsync()).InstalledVersion.Should().Be("1.1.0");
    }

    [Fact]
    public async Task The_commit_publishes_nothing_to_the_fleet()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var grant = NewGrant(installedVersion: "1.0.0");
        db.PluginGrants.Add(grant);
        await db.SaveAllAsync();
        db.PluginRepositories.Add(Repository(grant.RepositoryId));
        db.PluginRepositoryReleases.Add(Release(grant.RepositoryId, "1.1.0", TargetLayerDigest));
        await db.SaveAllAsync();
        var bus = Substitute.For<IClusterBus>();

        await Coordinator(db, bus).CommitAsync(grant.RepositoryId.ToString("D"), ModuleId, "1.1.0", CancellationToken.None);

        bus.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IClusterBus.PublishAsync)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_sibling_repository_already_at_target_does_not_short_circuit_this_repositorys_write()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var siblingRepositoryId = Guid.NewGuid();
        db.PluginInstallations.Add(new PluginInstallation(siblingRepositoryId, ModuleId, "1.1.0", Guid.NewGuid(), Now));
        var targetRepositoryId = Guid.NewGuid();
        db.PluginGrants.Add(NewGrant(installedVersion: "1.0.0", repositoryId: targetRepositoryId));
        await db.SaveAllAsync();

        await Commit(db, targetRepositoryId, "1.1.0");

        var installations = await db.PluginInstallations.AsNoTracking().ToListAsync();
        installations.Should().ContainSingle("the commit is the source switch, so the sibling's row is retired")
            .Which.Should().Match<PluginInstallation>(i => i.RepositoryId == targetRepositoryId && i.InstalledVersion == "1.1.0");
        installations.Should().NotContain(i => i.RepositoryId == siblingRepositoryId);
    }

    [Fact]
    public async Task The_commit_matches_by_plugin_type_within_the_same_repository()
    {
        const string OtherTypeId = "other-type";
        await using var db = await TestDbContextFactory.CreateAsync();
        var repositoryId = Guid.NewGuid();
        db.PluginGrants.Add(NewGrant(installedVersion: "1.0.0", repositoryId: repositoryId));
        db.PluginInstallations.Add(new PluginInstallation(repositoryId, OtherTypeId, "1.1.0", Guid.NewGuid(), Now));
        await db.SaveAllAsync();

        await Commit(db, repositoryId, "1.1.0");

        var installations = await db.PluginInstallations.AsNoTracking().ToListAsync();
        installations.Single(i => i.PluginTypeId == ModuleId).InstalledVersion.Should().Be("1.1.0");
        installations.Single(i => i.PluginTypeId == OtherTypeId).InstalledVersion.Should().Be("1.1.0");
        (await db.PluginGrants.AsNoTracking().SingleAsync()).InstalledVersion.Should().Be("1.1.0");
    }

    [Fact]
    public async Task The_commit_records_the_digest_of_the_version_it_committed()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var repositoryId = Guid.NewGuid();
        db.PluginRepositories.Add(Repository(repositoryId));
        db.PluginGrants.Add(NewGrant(installedVersion: "1.0.0", repositoryId: repositoryId));
        db.PluginRepositoryReleases.Add(Release(repositoryId, "1.2.0", DecoyLayerDigest));
        var release = Release(repositoryId, "1.1.0", TargetLayerDigest);
        db.PluginRepositoryReleases.Add(release);
        db.PluginInstallations.Add(InstallationAt("1.0.0", repositoryId, StaleDigest));
        await db.SaveAllAsync();

        await Commit(db, repositoryId, "1.1.0");

        var record = await ReadInstallationAsync(db);
        record.InstalledVersion.Should().Be("1.1.0");
        record.ArtifactSha256.Should().Be(TargetLayerDigest,
            "the release row's digest names the stored object, never the manifest's inner entry hash or a sibling's");
        var stored = await db.PluginRepositoryReleases.AsNoTracking().SingleAsync(r => r.Id == release.Id);
        record.ArtifactManifestJson.Should().Be(stored.ManifestJson);
    }

    [Fact]
    public async Task With_no_release_row_the_commit_is_refused_and_writes_nothing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var repositoryId = Guid.NewGuid();
        db.PluginGrants.Add(NewGrant(installedVersion: "1.0.0", repositoryId: repositoryId));
        db.PluginInstallations.Add(InstallationAt("1.0.0", repositoryId, StaleDigest));
        await db.SaveAllAsync();

        var act = () => Coordinator(db).CommitAsync(repositoryId.ToString("D"), ModuleId, "1.1.0", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no release with an artifact digest*");
        db.ChangeTracker.Clear();
        var record = await ReadInstallationAsync(db);
        record.InstalledVersion.Should().Be("1.0.0");
        record.ArtifactSha256.Should().Be(StaleDigest);
        (await db.PluginGrants.AsNoTracking().SingleAsync()).InstalledVersion.Should().Be("1.0.0");
    }

    [Fact]
    public async Task Committing_a_version_already_recorded_touches_no_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var grant = NewGrant(installedVersion: "1.1.0");
        db.PluginGrants.Add(grant);
        db.PluginInstallations.Add(new PluginInstallation(grant.RepositoryId, ModuleId, "1.1.0", Guid.NewGuid(), Now.AddDays(-1)));
        await db.SaveAllAsync();

        await Commit(db, grant.RepositoryId, "1.1.0");

        (await ReadInstallationAsync(db)).UpdatedAtUtc.Should().Be(Now.AddDays(-1));
        (await db.PluginGrants.AsNoTracking().SingleAsync()).UpdatedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task A_grant_without_the_deploy_code_still_records_the_version()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var grant = NewGrant(installedVersion: "1.0.0", permitsDeployment: false);
        db.PluginGrants.Add(grant);
        await db.SaveAllAsync();

        await Commit(db, grant.RepositoryId, "1.1.0");

        (await db.PluginGrants.AsNoTracking().SingleAsync()).InstalledVersion.Should().Be("1.1.0");
        (await ReadInstallationAsync(db)).InstalledVersion.Should().Be("1.1.0");
    }

    [Fact]
    public async Task With_no_grant_the_installation_record_still_moves()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var repositoryId = Guid.NewGuid();
        db.PluginInstallations.Add(InstallationAt("1.0.0", repositoryId, StaleDigest));
        await db.SaveAllAsync();

        await Commit(db, repositoryId, "1.1.0");

        (await ReadInstallationAsync(db)).InstalledVersion.Should().Be("1.1.0");
    }

    [Fact]
    public async Task The_commit_records_the_verdict_the_install_staged_for_that_version()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var grant = NewGrant(installedVersion: "1.0.0");
        db.PluginGrants.Add(grant);
        var installation = new PluginInstallation(grant.RepositoryId, ModuleId, "1.0.0", Guid.NewGuid(), Now);
        installation.SetSignature(SignatureStatus.Verified, "key-a");
        installation.StageSignature("1.1.0", SignatureStatus.Verified, "key-b");
        db.PluginInstallations.Add(installation);
        await db.SaveAllAsync();

        await Commit(db, grant.RepositoryId, "1.1.0");

        var record = await ReadInstallationAsync(db);
        record.SignatureStatus.Should().Be(SignatureStatus.Verified);
        record.VerifyingPublicKeyEd25519.Should().Be("key-b");
    }

    [Fact]
    public async Task The_commit_drops_a_verdict_it_cannot_vouch_for()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var grant = NewGrant(installedVersion: "1.0.0");
        db.PluginGrants.Add(grant);
        var installation = new PluginInstallation(grant.RepositoryId, ModuleId, "1.0.0", Guid.NewGuid(), Now);
        installation.SetSignature(SignatureStatus.Verified, "key-a");
        installation.StageSignature("9.9.9", SignatureStatus.Verified, "key-b");
        db.PluginInstallations.Add(installation);
        await db.SaveAllAsync();

        await Commit(db, grant.RepositoryId, "1.1.0");

        var record = await ReadInstallationAsync(db);
        record.SignatureStatus.Should().Be(SignatureStatus.Unknown);
        record.VerifyingPublicKeyEd25519.Should().BeNull();
    }

    private static async Task Commit(ReeveDbContext db, Guid repositoryId, string version)
    {
        if (!await db.PluginRepositoryReleases.AnyAsync(r => r.RepositoryId == repositoryId && r.Version == version))
        {
            if (!await db.PluginRepositories.AnyAsync(r => r.Id == repositoryId))
            {
                db.PluginRepositories.Add(Repository(repositoryId));
            }

            db.PluginRepositoryReleases.Add(Release(repositoryId, version, TargetLayerDigest));
            await db.SaveAllAsync();
        }

        await Coordinator(db).CommitAsync(repositoryId.ToString("D"), ModuleId, version, CancellationToken.None);
        db.ChangeTracker.Clear();
    }

    private static ModuleSwapCoordinator Coordinator(ReeveDbContext db, IClusterBus? bus = null)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("leader-1");
        return new ModuleSwapCoordinator(
            bus ?? Substitute.For<IClusterBus>(),
            identity,
            Substitute.For<IModuleSwapReporter>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateWalkTrigger>(),
            new TestClock(Now),
            ScopeFactoryForTests.Handing(db),
            NullLogger<ModuleSwapCoordinator>.Instance,
            Substitute.For<IPluginRollCensus>(), Substitute.For<IOwnershipCoordinationMode>());
    }

    private static PluginRepository Repository(Guid id) => new(
        id, $"repo-{id:N}", "Repository", null, true, PluginRepositoryProvider.GitHub, Guid.NewGuid(), Now);

    private static PluginRepositoryRelease Release(Guid repositoryId, string version, string sha256) => new(
        Guid.NewGuid(), repositoryId, version, Now,
        $$"""{"pluginTypeId":"{{ModuleId}}","version":"{{version}}","sha256":"{{ManifestInnerDigest}}"}""",
        $"registry.example/reeve-common-plugins/{ModuleId}:{version}", sha256, isYanked: false, Now);

    private static PluginInstallation InstallationAt(string version, Guid repositoryId, string artifactSha256)
    {
        var installation = new PluginInstallation(repositoryId, ModuleId, version, Guid.NewGuid(), Now);
        installation.SetArtifactSnapshot(artifactSha256, $$"""{"version":"{{version}}"}""");
        return installation;
    }

    private static async Task<PluginInstallation> ReadInstallationAsync(ReeveDbContext db)
    {
        db.ChangeTracker.Clear();
        return await db.PluginInstallations.AsNoTracking().SingleAsync(i => i.PluginTypeId == ModuleId);
    }

    private static PluginGrant NewGrant(
        string installedVersion, Guid? repositoryId = null, bool permitsDeployment = true) => new(
        repositoryId ?? Guid.NewGuid(), ModuleId,
        grantedCodes: permitsDeployment ? [DeploymentGrantPrecedence.DeployCode] : [],
        grantedDeviceTypes: Array.Empty<string>(),
        grantedHosts: Array.Empty<string>(), Now, installedVersion: installedVersion);
}
