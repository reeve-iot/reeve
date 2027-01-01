using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class PluginPoolApplicationsMigrationTests
{
    private const string BeforeMigration = "20261214131637_AddWorkloadApplications";
    private static readonly DateTimeOffset Moment = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Migrating_a_database_with_a_pool_keeps_it_as_a_pool_Reeve_did_not_deploy()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Migrating_a_database_with_a_pool_keeps_it_as_a_pool_Reeve_did_not_deploy), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration);
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"INSERT INTO integration.plugin_pools (id, name, token_hash, created_at_utc) VALUES ('garage', 'Garage', 'hash', {Moment})"));

        await db.Database.MigrateAsync();

        var pool = await db.PluginPools.AsNoTracking().SingleAsync(candidate => candidate.Id == "garage");
        pool.ApplicationId.Should().BeNull();
        pool.ProtectedToken.Should().BeNull();
        pool.TokenHash.Should().Be("hash");
    }

    [Fact]
    public async Task A_row_with_an_application_and_no_protected_token_is_refused_by_the_database()
    {
        await using var db = await MigratedAsync(nameof(A_row_with_an_application_and_no_protected_token_is_refused_by_the_database));

        var insert = () => db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"INSERT INTO integration.plugin_pools (id, name, token_hash, created_at_utc, application_id) VALUES ('garage', 'Garage', 'hash', {Moment}, {Guid.NewGuid()})"));

        (await insert.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task Two_pools_of_one_application_are_refused_by_the_database()
    {
        await using var db = await MigratedAsync(nameof(Two_pools_of_one_application_are_refused_by_the_database));
        var applicationId = Guid.NewGuid();
        db.PluginPools.Add(PluginPool.ForApplication("garage", "Garage", "hash-garage", "protected-garage", applicationId, Moment));
        await db.SaveChangesAsync();
        db.PluginPools.Add(PluginPool.ForApplication("attic", "Attic", "hash-attic", "protected-attic", applicationId, Moment));

        var save = () => db.SaveChangesAsync();

        (await save.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task A_deployed_pool_round_trips_its_application_and_its_protected_token()
    {
        await using var db = await MigratedAsync(nameof(A_deployed_pool_round_trips_its_application_and_its_protected_token));
        var applicationId = Guid.NewGuid();
        db.PluginPools.Add(PluginPool.ForApplication("garage", "Garage", "hash", "protected", applicationId, Moment));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var pool = await db.PluginPools.AsNoTracking().SingleAsync(candidate => candidate.ApplicationId == applicationId);

        pool.Id.Should().Be("garage");
        pool.ProtectedToken.Should().Be("protected");
    }

    private static async Task<ReeveDbContext> MigratedAsync(string name)
    {
        var db = await TestDbContextFactory.CreateAsync(name, ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.Database.MigrateAsync();
        return db;
    }
}
