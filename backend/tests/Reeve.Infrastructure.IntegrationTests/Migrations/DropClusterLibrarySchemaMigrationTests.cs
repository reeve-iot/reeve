using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.Changes;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class DropClusterLibrarySchemaMigrationTests
{
    private const string LastMigrationOfRelease151 = "20261215105021_AddPluginPoolApplications";

    [Fact]
    public async Task The_schema_an_earlier_release_left_goes_with_everything_in_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(The_schema_an_earlier_release_left_goes_with_everything_in_it), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(LastMigrationOfRelease151);
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlRawAsync(
            """
            CREATE SCHEMA reeve_cluster;
            CREATE TABLE reeve_cluster.cluster (version_floor text);
            INSERT INTO reeve_cluster.cluster VALUES (NULL);
            CREATE TABLE reeve_cluster.member (replica_id text PRIMARY KEY);
            CREATE FUNCTION reeve_cluster.cursor_valid() RETURNS boolean LANGUAGE sql AS 'SELECT true';
            """));

        await db.Database.MigrateAsync();

        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await db.Database.SqlQueryRaw<bool>("SELECT to_regnamespace('reeve_cluster') IS NULL AS \"Value\"").SingleAsync()).Should().BeTrue();
    }
}
