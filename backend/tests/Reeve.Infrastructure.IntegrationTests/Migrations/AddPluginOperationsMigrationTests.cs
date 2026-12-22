using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class AddPluginOperationsMigrationTests
{
    private const string BeforeMigration = "20261222112235_DropBootStateAndRetireSafeMode";

    [Fact]
    public async Task A_database_with_roll_turns_tombstones_and_a_deletion_holder_loses_them_and_keeps_its_instances()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(AddPluginOperationsMigrationTests), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration);
        var instanceId = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO integration.plugin_roll_turns (plugin_type_id, intent_id, turn_id, target_version)
            VALUES ('acme.lamp', gen_random_uuid(), gen_random_uuid(), '2.0.0')
            """);
        await db.Database.ExecuteSqlRawAsync("INSERT INTO core.plugin_uninstall_tombstones (type_id) VALUES ('acme.gone')");
        db.PluginInstances.Add(new Reeve.Domain.Entities.PluginInstance(instanceId, "acme.lamp", "Lamp", true, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE integration.plugin_instances SET deletion_holder = 'replica-a'");

        await db.Database.MigrateAsync();

        db.ChangeTracker.Clear();
        (await db.PluginInstances.SingleAsync(instance => instance.PluginTypeId == "acme.lamp")).Id.Should().Be(instanceId);
        (await ExistsAsync(db, "to_regclass('integration.plugin_roll_turns')")).Should().BeFalse();
        (await ExistsAsync(db, "to_regclass('core.plugin_uninstall_tombstones')")).Should().BeFalse();
        (await ExistsAsync(db, "to_regclass('integration.plugin_operations')")).Should().BeTrue();
    }

    private static Task<bool> ExistsAsync(ReeveDbContext db, string regclass) =>
        db.Database.SqlQueryRaw<bool>($"SELECT {regclass} IS NOT NULL AS \"Value\"").SingleAsync();
}
