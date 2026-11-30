using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

[Collection("InfrastructureIntegration")]
public sealed class RepositoryStrategyPersistenceTests
{
    private static readonly Guid OwnerUserId = Guid.Parse("6f0b8a52-3c1e-4d7a-9b25-0e4c7f1a2d93");

    [Theory]
    [InlineData(RepositoryStrategy.Release)]
    [InlineData(RepositoryStrategy.Tag)]
    [InlineData(RepositoryStrategy.Branch)]
    public async Task A_blueprint_repository_reads_back_the_strategy_it_was_created_with(RepositoryStrategy strategy)
    {
        await using var db = TestDbContextFactory.Create($"{nameof(A_blueprint_repository_reads_back_the_strategy_it_was_created_with)}_{strategy}");
        await db.SeedUserAsync(OwnerUserId);
        var repository = new BlueprintRepository(Guid.NewGuid(), "Blueprints", "https://git.example/blueprints.git", "main", "/",
            null, enabled: true, BlueprintTrustLevel.Community, OwnerUserId, DateTimeOffset.UtcNow, strategy, @ref: "v1.0.0");
        db.BlueprintRepositories.Add(repository);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.BlueprintRepositories.AsNoTracking().SingleAsync(entity => entity.Id == repository.Id);

        stored.Strategy.Should().Be(strategy);
    }

    [Theory]
    [InlineData(RepositoryStrategy.Release)]
    [InlineData(RepositoryStrategy.Tag)]
    [InlineData(RepositoryStrategy.Branch)]
    public async Task A_widget_repository_reads_back_the_strategy_it_was_created_with(RepositoryStrategy strategy)
    {
        await using var db = TestDbContextFactory.Create($"{nameof(A_widget_repository_reads_back_the_strategy_it_was_created_with)}_{strategy}");
        await db.SeedUserAsync(OwnerUserId);
        var repository = new WidgetRepository(Guid.NewGuid(), "Widgets", "registry.example.com/widgets", "main", "/",
            null, enabled: true, WidgetTrustLevel.Community, OwnerUserId, DateTimeOffset.UtcNow, strategy, @ref: "v1.0.0");
        db.WidgetRepositories.Add(repository);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.WidgetRepositories.AsNoTracking().SingleAsync(entity => entity.Id == repository.Id);

        stored.Strategy.Should().Be(strategy);
    }
}
