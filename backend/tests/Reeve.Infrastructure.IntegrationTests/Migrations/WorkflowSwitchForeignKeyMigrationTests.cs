using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowSwitchForeignKeyMigrationTests
{
    private const string BeforeMigration = "20270101105248_OnePluginUpdateRecord";

    [Fact]
    public async Task Switches_of_deleted_workflows_are_removed_and_those_of_existing_ones_keep_their_value()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Switches_of_deleted_workflows_are_removed_and_those_of_existing_ones_keep_their_value), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration, TestContext.Current.CancellationToken);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var switchedOff = SeededWorkflow.New(Guid.NewGuid(), "Off", null, "{}", null, null, true, userId, DateTimeOffset.UtcNow);
        var switchedOn = SeededWorkflow.New(Guid.NewGuid(), "On", null, "{}", null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(switchedOff);
        await db.SeedWorkflowAsync(switchedOn);
        db.WorkflowEnabledStates.AddRange(
            new WorkflowEnabledState(switchedOff.Id, false),
            new WorkflowEnabledState(switchedOn.Id, true),
            new WorkflowEnabledState(Guid.NewGuid(), false),
            new WorkflowEnabledState(Guid.NewGuid(), true));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);

        (await db.WorkflowEnabledStates.AsNoTracking()
                .ToDictionaryAsync(state => state.WorkflowId, state => state.IsEnabled, TestContext.Current.CancellationToken))
            .Should().BeEquivalentTo(new Dictionary<Guid, bool> { [switchedOff.Id] = false, [switchedOn.Id] = true });
    }
}
