using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class PluginPoolRequiredProcessesMigrationTests
{
    private const string BeforeMigration = "20261208212336_AddPluginPools";
    private static readonly DateTimeOffset Moment = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Migrating_a_database_with_pools_gives_each_pool_a_required_count_of_one()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Migrating_a_database_with_pools_gives_each_pool_a_required_count_of_one),
            ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration);
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"INSERT INTO integration.plugin_pools (id, name, token_hash, created_at_utc) VALUES ('garage', 'Garage', 'hash', {Moment})"));

        await db.Database.MigrateAsync();

        (await Counts(db, "SELECT required_processes AS \"Value\" FROM integration.plugin_pools WHERE id = 'garage'"))
            .Should().Equal(1);
    }

    [Fact]
    public async Task A_row_written_without_the_column_by_the_previous_build_gets_one_and_a_stored_none_survives_a_previous_build_update()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(A_row_written_without_the_column_by_the_previous_build_gets_one_and_a_stored_none_survives_a_previous_build_update),
            ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.Database.MigrateAsync();

        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"INSERT INTO integration.plugin_pools (id, name, token_hash, created_at_utc) VALUES ('older', 'Older', 'hash', {Moment})"));
        db.PluginPools.Add(new PluginPool("quiet", "Quiet", "hash", Moment, requiredProcesses: 0));
        await db.SaveChangesAsync();
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync($"UPDATE integration.plugin_pools SET name = 'Renamed', token_hash = 'other' WHERE id = 'quiet'"));

        (await Counts(db, "SELECT required_processes AS \"Value\" FROM integration.plugin_pools WHERE id = 'older'")).Should().Equal(1);
        (await Counts(db, "SELECT required_processes AS \"Value\" FROM integration.plugin_pools WHERE id = 'quiet'")).Should().Equal(0);
    }

    private static Task<List<int>> Counts(ReeveDbContext db, string sql) => db.Database.SqlQueryRaw<int>(sql).ToListAsync();
}
