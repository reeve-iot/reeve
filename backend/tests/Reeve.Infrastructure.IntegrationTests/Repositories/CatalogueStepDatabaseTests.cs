using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Repositories.Sync;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Repositories;

[Collection("InfrastructureIntegration")]
public sealed class CatalogueStepDatabaseTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_due_repositories_of_every_kind_are_read_from_the_database_and_synced()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"catalogue_step_{Guid.NewGuid():n}");
        var actorId = Guid.NewGuid();
        await db.SeedUserAsync(actorId);
        await db.ResourceIndexes.ExecuteDeleteAsync();
        await db.PluginRepositories.ExecuteDeleteAsync();
        var index = new ResourceIndex(Guid.NewGuid(), "Acme", "https://github.com/acme/index.json", "main", 0, null, actorId, Now);
        var never = new PluginRepository(Guid.NewGuid(), "acme/never", "Never", null, true, PluginRepositoryProvider.GitHub, actorId, Now);
        var fresh = new PluginRepository(Guid.NewGuid(), "acme/fresh", "Fresh", null, true, PluginRepositoryProvider.GitHub, actorId, Now);
        fresh.MarkSyncSuccess(Now.AddHours(-5));
        var failed = new PluginRepository(Guid.NewGuid(), "acme/failed", "Failed", null, true, PluginRepositoryProvider.GitHub, actorId, Now);
        failed.MarkSyncError("offline", Now.AddMinutes(-5));
        var blueprint = new BlueprintRepository(
            Guid.NewGuid(), "Blueprints", "https://github.com/acme/blueprints", "main", "/", null, true, BlueprintTrustLevel.Community, actorId, Now);
        var widget = new WidgetRepository(
            Guid.NewGuid(), "Widgets", "https://github.com/acme/widgets", "main", "/", null, true, WidgetTrustLevel.Community, actorId, Now);
        db.AddRange(index, never, fresh, failed, blueprint, widget);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var synced = new List<Guid>();
        var syncs = Substitute.For<IRepositorySyncs>();
        syncs.SyncAsync(default, default, default, default, default).ReturnsForAnyArgs(call =>
        {
            synced.Add(call.ArgAt<Guid>(1));
            return new RepositorySyncResult.Synced();
        });
        var indexes = new IndexesConfigFromRows(db);
        var step = new CatalogueStep(
            db, indexes, new ManagedIndexRows(db, indexes, null!, Substitute.For<ISystemClock>()), Substitute.For<IPluginSystemUserResolver>(),
            syncs, new CatalogueMemory(), new FakeTimeProvider(Now), NullLogger<CatalogueStep>.Instance);

        var outcome = await step.RunAsync(CancellationToken.None);

        synced.Should().BeEquivalentTo([index.Id, never.Id, failed.Id, blueprint.Id, widget.Id]);
        synced[0].Should().Be(index.Id);
        outcome.Should().BeOfType<StepOutcome.Done>().Which.Detail.Should().Be("1 of 5 repositories failed", "the failed row still carries its error");
        db.ChangeTracker.Entries().Should().BeEmpty();
    }
}
