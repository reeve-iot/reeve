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
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintRepositoryServiceInstallationScopeTests : IDisposable
{
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private readonly Guid installer = Guid.NewGuid();
    private readonly Guid installationId = Guid.NewGuid();

    public BlueprintRepositoryServiceInstallationScopeTests()
    {
        db.BlueprintInstallations.Add(new BlueprintInstallation(
            installationId, Guid.NewGuid(), Guid.NewGuid(), "bp", "1.0.0", null, DateTimeOffset.UnixEpoch, installer));
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    private BlueprintRepositoryService CreateService() => new(
        db: db, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: Substitute.For<IAuditWriter>(),
        clock: Substitute.For<ISystemClock>(), httpClientFactory: null!,
        bindingValidator: null!, options: null!, objectStorageProvider: null!, authorizationService: null!,
        hostPolicy: null!, credentialStore: null!, ssrfGuard: null!,
        blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
        scopeFactory: null!, changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(),
        indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(),
        capabilities: DeploymentCapabilities.All, blockRegistry: null!, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);

    [Fact]
    public async Task Uninstalling_another_users_installation_is_not_found_and_keeps_it()
    {
        var act = () => CreateService().UninstallBlueprintAsync(Guid.NewGuid(), installationId);

        await act.Should().ThrowAsync<BlueprintInstallationNotFoundException>();
        (await db.BlueprintInstallations.AnyAsync(i => i.Id == installationId)).Should().BeTrue();
    }

    [Fact]
    public async Task The_installer_uninstalls_their_own_installation()
    {
        await CreateService().UninstallBlueprintAsync(installer, installationId);

        (await db.BlueprintInstallations.AnyAsync(i => i.Id == installationId)).Should().BeFalse();
    }
}
