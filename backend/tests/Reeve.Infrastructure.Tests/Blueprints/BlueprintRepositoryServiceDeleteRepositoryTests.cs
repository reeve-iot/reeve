using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintRepositoryServiceDeleteRepositoryTests : IDisposable
{
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private readonly IObjectStorageProvider storage = TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid actorId = Guid.NewGuid();

    public BlueprintRepositoryServiceDeleteRepositoryTests()
    {
        db.BlueprintRepositories.Add(new BlueprintRepository(
            repoId, "community", "https://github.com/acme/blueprints", "main", "/", null, true,
            BlueprintTrustLevel.Community, actorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    private BlueprintRepositoryService CreateService() => new(
        db: db, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: Substitute.For<IAuditWriter>(),
        clock: Substitute.For<ISystemClock>(), httpClientFactory: null!,
        bindingValidator: null!, options: null!, objectStorageProvider: storage, authorizationService: null!,
        hostPolicy: null!, credentialStore: null!, ssrfGuard: null!,
        blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
        scopeFactory: null!, changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(),
        indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(),
        capabilities: DeploymentCapabilities.All, blockRegistry: null!, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);

    private BlueprintInstall SeedInstallHistory(bool softDeleted)
    {
        var install = new BlueprintInstall(Guid.NewGuid(), repoId, "bp", "1.0.0", DateTimeOffset.UnixEpoch, actorId);
        if (softDeleted)
            install.SoftDelete(DateTimeOffset.UnixEpoch);
        db.BlueprintInstalls.Add(install);
        db.SaveChanges();
        storage.ForCore("blueprint-marketplace")
            .PutBytesAsync(install.ObjectStorageKey, Encoding.UTF8.GetBytes("{}"), options: null)
            .GetAwaiter().GetResult();
        return install;
    }

    [Fact]
    public async Task Deleting_a_repository_after_marketplace_installs_removes_their_history_and_snapshots()
    {
        var uninstalled = SeedInstallHistory(softDeleted: true);
        var orphaned = SeedInstallHistory(softDeleted: false);

        await CreateService().DeleteRepositoryAsync(actorId, repoId);

        (await db.BlueprintRepositories.AnyAsync(r => r.Id == repoId)).Should().BeFalse();
        (await db.BlueprintInstalls.AnyAsync()).Should().BeFalse();
        var marketplace = storage.ForCore("blueprint-marketplace");
        (await marketplace.ExistsAsync(uninstalled.ObjectStorageKey)).Should().BeFalse();
        (await marketplace.ExistsAsync(orphaned.ObjectStorageKey)).Should().BeFalse();
    }

    [Fact]
    public async Task Deleting_a_repository_keeps_another_users_installation_as_a_blueprint_that_left_the_catalogue()
    {
        var otherUser = Guid.NewGuid();
        var installation = new BlueprintInstallation(
            Guid.NewGuid(), Guid.NewGuid(), repoId, "bp", "1.0.0", null, DateTimeOffset.UnixEpoch, otherUser);
        db.BlueprintInstallations.Add(installation);
        db.SaveChanges();

        await CreateService().DeleteRepositoryAsync(actorId, repoId);

        (await db.BlueprintRepositories.AnyAsync(r => r.Id == repoId)).Should().BeFalse();
        (await db.BlueprintInstallations.AnyAsync(i => i.Id == installation.Id)).Should().BeTrue();
        var update = () => CreateService().UpdateInstallationAsync(otherUser, Guid.NewGuid(), installation.Id);
        await update.Should().ThrowAsync<BlueprintNotFoundException>();
    }
}
