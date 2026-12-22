using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.Automations.Marks;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class AddTriggerMarksMigrationTests
{
    private const string BeforeMigration = "20261220233140_AddPluginPoolReplicas";

    [Fact]
    public async Task Schedules_that_existed_start_with_a_mark_of_the_upgrade_and_other_triggers_with_none()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Schedules_that_existed_start_with_a_mark_of_the_upgrade_and_other_triggers_with_none), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration, TestContext.Current.CancellationToken);
        var triggers = await TriggerMarkSeed.TriggersAsync(db, "Cron", "sun", "SUN", "Webhook", "DeviceEvent");

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);

        var marks = await db.TriggerMarks.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
        marks.Select(mark => mark.TriggerId).Should().BeEquivalentTo(triggers.Take(3));
        marks.Should().OnlyContain(mark => mark.Subject == string.Empty && mark.AtUtc > TriggerMarkSeed.Moment);
    }
}
