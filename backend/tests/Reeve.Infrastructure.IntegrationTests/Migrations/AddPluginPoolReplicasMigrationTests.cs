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
public sealed class AddPluginPoolReplicasMigrationTests
{
    private const string BeforeMigration = "20261220102222_MovePluginRollTurnsToIntegrationSchema";

    [Fact]
    public async Task A_pool_that_existed_runs_one_replica_and_a_pool_the_previous_build_inserts_does_too()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(A_pool_that_existed_runs_one_replica_and_a_pool_the_previous_build_inserts_does_too), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration);
        await InsertPoolWithoutReplicasAsync(db, "before");

        await db.Database.MigrateAsync();
        await InsertPoolWithoutReplicasAsync(db, "during-roll");

        var pools = await db.Set<PluginPool>().AsNoTracking().ToDictionaryAsync(pool => pool.Id);
        pools["before"].Replicas.Should().Be(1);
        pools["during-roll"].Replicas.Should().Be(1);
    }

    private static Task<int> InsertPoolWithoutReplicasAsync(ReeveDbContext db, string id) =>
        db.ArrangeByHandAsync(() => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO integration.plugin_pools (id, name, token_hash, created_at_utc) VALUES ({0}, {0}, 'hash', now())",
            id));
}
