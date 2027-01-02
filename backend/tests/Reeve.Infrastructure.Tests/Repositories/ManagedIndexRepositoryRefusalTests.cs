using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Widgets;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class ManagedIndexRepositoryRefusalTests : IDisposable
{
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly IndexConfig Declared = DeclaredIndexes.Index("acme");

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();

    public void Dispose() => db.Dispose();

    private WidgetRepositoryService Widgets(IFeatureConfig<IndexesConfig> indexes) => new(
        db, audit, clock: null!, httpClientFactory: null!, objectStorageProvider: null!, hostPolicy: null!,
        credentialStore: null!, ociClient: null!, ssrfGuard: null!, blockedEgressRecorder: null!, indexesConfig: indexes,
        capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), host: Reeve.Application.Versioning.HostRuntimeVersion.Current);

    private BlueprintRepositoryService Blueprints(IFeatureConfig<IndexesConfig> indexes) => new(
        db, workflowDb: null!, settlements: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, audit, clock: null!, httpClientFactory: null!,
        bindingValidator: null!, options: null!, objectStorageProvider: null!, authorizationService: null!,
        hostPolicy: null!, credentialStore: null!, ssrfGuard: null!, blockedEgressRecorder: null!,
        scopeFactory: null!, indexes, Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, blockRegistry: null!, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance, expressionNames: null!);

    private async Task<Guid> SeedWidgetAsync(Guid? ownerIndexId)
    {
        var repo = new WidgetRepository(Guid.NewGuid(), "Widgets", $"registry.example.org/{Guid.NewGuid():N}", "main", "/", null,
            true, WidgetTrustLevel.Community, Actor, DateTimeOffset.UnixEpoch, ownerIndexId: ownerIndexId);
        db.WidgetRepositories.Add(repo);
        await db.SaveChangesAsync();
        return repo.Id;
    }

    private async Task<Guid> SeedBlueprintAsync(Guid? ownerIndexId)
    {
        var repo = new BlueprintRepository(Guid.NewGuid(), "Blueprints", $"https://github.com/acme/{Guid.NewGuid():N}", "main", "/", null,
            true, BlueprintTrustLevel.Community, Actor, DateTimeOffset.UnixEpoch, ownerIndexId: ownerIndexId);
        db.BlueprintRepositories.Add(repo);
        await db.SaveChangesAsync();
        return repo.Id;
    }

    [Fact]
    public async Task A_widget_repository_owned_by_a_declared_index_can_be_neither_edited_nor_deleted()
    {
        var id = await SeedWidgetAsync(Declared.Id);
        var service = Widgets(new DeclaredIndexes(Declared));

        var edit = () => service.UpdateRepositoryAsync(Actor, id, new UpdateWidgetRepositoryRequest(null, null, null, null, false));
        var delete = () => service.DeleteRepositoryAsync(Actor, id);

        (await edit.Should().ThrowAsync<FeatureManagedException>()).Which.Feature.Should().Be(FeatureKeys.Indexes);
        await delete.Should().ThrowAsync<FeatureManagedException>();
        (await db.WidgetRepositories.AsNoTracking().SingleAsync()).Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task A_widget_repository_owned_by_an_undeclared_index_or_by_none_is_still_deletable()
    {
        var undeclared = await SeedWidgetAsync(Guid.NewGuid());
        var standalone = await SeedWidgetAsync(null);
        var service = Widgets(new DeclaredIndexes(Declared));

        await service.DeleteRepositoryAsync(Actor, undeclared);
        await service.DeleteRepositoryAsync(Actor, standalone);

        (await db.WidgetRepositories.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_repository_owned_by_an_index_stays_editable_while_the_indexes_come_from_the_database()
    {
        var id = await SeedWidgetAsync(Declared.Id);
        var databaseMode = Substitute.For<IFeatureConfig<IndexesConfig>>();

        await Widgets(databaseMode).DeleteRepositoryAsync(Actor, id);

        (await db.WidgetRepositories.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_blueprint_repository_owned_by_a_declared_index_can_be_neither_edited_nor_deleted()
    {
        var id = await SeedBlueprintAsync(Declared.Id);
        var service = Blueprints(new DeclaredIndexes(Declared));

        var edit = () => service.UpdateRepositoryAsync(Actor, id, new UpdateBlueprintRepositoryRequest(null, null, null, null, false));
        var delete = () => service.DeleteRepositoryAsync(Actor, id);

        (await edit.Should().ThrowAsync<FeatureManagedException>()).Which.Feature.Should().Be(FeatureKeys.Indexes);
        await delete.Should().ThrowAsync<FeatureManagedException>();
        (await db.BlueprintRepositories.AsNoTracking().SingleAsync()).Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task A_blueprint_repository_owned_by_an_undeclared_index_or_by_none_is_still_deletable()
    {
        var undeclared = await SeedBlueprintAsync(Guid.NewGuid());
        var standalone = await SeedBlueprintAsync(null);
        var service = Blueprints(new DeclaredIndexes(Declared));

        await service.DeleteRepositoryAsync(Actor, undeclared);
        await service.DeleteRepositoryAsync(Actor, standalone);

        (await db.BlueprintRepositories.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_repository_owned_by_an_undeclared_index_cannot_be_edited_back_on_while_the_indexes_are_managed()
    {
        var widget = await SeedWidgetAsync(Guid.NewGuid());
        var blueprint = await SeedBlueprintAsync(Guid.NewGuid());

        var editWidget = () => Widgets(new DeclaredIndexes(Declared)).UpdateRepositoryAsync(Actor, widget, new UpdateWidgetRepositoryRequest(null, null, null, null, true));
        var editBlueprint = () => Blueprints(new DeclaredIndexes(Declared)).UpdateRepositoryAsync(Actor, blueprint, new UpdateBlueprintRepositoryRequest(null, null, null, null, true));

        await editWidget.Should().ThrowAsync<FeatureManagedException>();
        await editBlueprint.Should().ThrowAsync<FeatureManagedException>();
    }
}
