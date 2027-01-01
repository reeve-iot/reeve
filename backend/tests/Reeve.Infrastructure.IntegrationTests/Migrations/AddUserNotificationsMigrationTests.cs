using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class AddUserNotificationsMigrationTests
{
    private const string BeforeMigration = "20261220233140_AddPluginPoolReplicas";

    [Fact]
    public async Task A_waiting_alert_row_survives_the_migration_and_the_previous_builds_insert_still_works_after_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync("user_notifications_migration", ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration);
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.alerts (id, fingerprint, kind, parameters, severity, lifecycle, message, active, state, occurrence,
                occurrence_count, first_seen_at_utc, last_seen_at_utc, attention_epoch, attention_since_utc)
            VALUES (gen_random_uuid(), 'fp', 'cluster.start_refused', jsonb_build_object(), 1, 'Condition', 'm', true, 'Open', 1, 1, now(), now(), 1, now())
            """));
        await InsertAsPreviousBuildAsync(1);

        await db.Database.MigrateAsync();
        await InsertAsPreviousBuildAsync(2);

        var claimed = await new EfAlertDeliveryOutbox(db).ClaimAsync([SeedIds.SystemPluginInstanceId], []);
        claimed.Select(row => row.Occurrence).Should().BeEquivalentTo(new int?[] { 1, 2 });
        claimed.Should().OnlyContain(row => row.ExpiresAtUtc > row.CreatedAtUtc && row.UserNotificationId == null);
        (await db.PluginInstances.AsNoTracking().SingleAsync(row => row.Id == SeedIds.SystemPluginInstanceId)).IsNotificationSink.Should().BeFalse();

        Task InsertAsPreviousBuildAsync(int occurrence) => db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.alert_delivery_outbox (alert_id, fingerprint, occurrence, severity, sink_instance_id, title, message, level, state, attempts)
            SELECT id, fingerprint, {occurrence}, severity, {SeedIds.SystemPluginInstanceId}, 't', 'm', 'error', 'Pending', 0 FROM core.alerts
            """));
    }
}
