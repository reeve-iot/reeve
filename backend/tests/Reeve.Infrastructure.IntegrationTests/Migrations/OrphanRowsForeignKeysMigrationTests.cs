using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class OrphanRowsForeignKeysMigrationTests
{
    private const string BeforeMigration = "20261229192549_CompressDeviceTelemetry";

    private static readonly DateTimeOffset Moment = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Suggestions_and_dashboards_without_their_parent_rows_are_removed_and_the_others_stay()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Suggestions_and_dashboards_without_their_parent_rows_are_removed_and_the_others_stay), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration, TestContext.Current.CancellationToken);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var left = Guid.NewGuid();
        var right = Guid.NewGuid();
        db.SeedLogicalDevices(left, right);
        var valid = new MergeSuggestion(left, right, MergeMatchKind.Ieee, "valid", Moment);
        db.MergeSuggestions.AddRange(valid,
            new MergeSuggestion(left, Guid.NewGuid(), MergeMatchKind.Ieee, "one side gone", Moment),
            new MergeSuggestion(Guid.NewGuid(), Guid.NewGuid(), MergeMatchKind.Ieee, "both gone", Moment));
        var kept = new UserDashboard(Guid.NewGuid(), userId, "Kept", "{}", 0, Moment);
        db.UserDashboards.AddRange(kept, new UserDashboard(Guid.NewGuid(), Guid.NewGuid(), "Left behind", "{}", 0, Moment));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);

        (await db.MergeSuggestions.AsNoTracking().Select(row => row.Id).ToListAsync(TestContext.Current.CancellationToken))
            .Should().Equal(valid.Id);
        (await db.UserDashboards.AsNoTracking().Select(row => row.Id).ToListAsync(TestContext.Current.CancellationToken))
            .Should().Equal(kept.Id);
    }
}
