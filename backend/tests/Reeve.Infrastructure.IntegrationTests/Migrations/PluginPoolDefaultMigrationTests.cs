using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class PluginPoolDefaultMigrationTests
{
    private const string BeforeMigration = "20261213151240_BindWebhookInvocationOwner";
    private static readonly DateTimeOffset Moment = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Migrating_a_database_with_pools_marks_no_pool_as_the_default_and_writes_no_placement()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Migrating_a_database_with_pools_marks_no_pool_as_the_default_and_writes_no_placement),
            ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration);
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"INSERT INTO integration.plugin_pools (id, name, token_hash, created_at_utc) VALUES ('garage', 'Garage', 'hash', {Moment})"));

        await db.Database.MigrateAsync();

        (await Counts(db, "SELECT count(*)::int AS \"Value\" FROM integration.plugin_pools WHERE is_default")).Should().Equal(0);
        (await Counts(db, "SELECT count(*)::int AS \"Value\" FROM integration.plugin_pool_assignments")).Should().Equal(0);
    }

    [Fact]
    public async Task A_row_written_without_the_column_by_the_previous_build_is_not_the_default_and_a_second_default_is_refused()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(A_row_written_without_the_column_by_the_previous_build_is_not_the_default_and_a_second_default_is_refused),
            ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.Database.MigrateAsync();

        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"INSERT INTO integration.plugin_pools (id, name, token_hash, created_at_utc) VALUES ('older', 'Older', 'hash', {Moment})"));
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"INSERT INTO integration.plugin_pools (id, name, token_hash, created_at_utc, is_default) VALUES ('first', 'First', 'hash-a', {Moment}, true)"));
        var second = () => db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"INSERT INTO integration.plugin_pools (id, name, token_hash, created_at_utc, is_default) VALUES ('second', 'Second', 'hash-b', {Moment}, true)"));

        (await Counts(db, "SELECT count(*)::int AS \"Value\" FROM integration.plugin_pools WHERE id = 'older' AND NOT is_default")).Should().Equal(1);
        await second.Should().ThrowAsync<Exception>();
    }

    private static Task<List<int>> Counts(ReeveDbContext db, string sql) => db.Database.SqlQueryRaw<int>(sql).ToListAsync();
}
