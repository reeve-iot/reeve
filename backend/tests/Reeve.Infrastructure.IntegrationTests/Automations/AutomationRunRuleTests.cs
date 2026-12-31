using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class AutomationRunRuleTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(true, 1, false)]
    [InlineData(true, 2, false)]
    [InlineData(false, 0, false)]
    [InlineData(false, 1, false)]
    public async Task The_database_and_a_loaded_automation_agree_on_whether_it_runs(bool switchedOn, int holds, bool runs)
    {
        await using var db = await TestDbContextFactory.CreateAsync($"run-rule-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, switchedOn, false, userId, Now);
        db.Automations.Add(automation);
        string[] reasons = [AutomationDisabledReasons.DeviceModel, AutomationDisabledReasons.DeviceRemoved];
        db.AutomationHolds.AddRange(reasons.Take(holds).Select(reason => new AutomationHold(automation.Id, reason, null, Now)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var queried = await db.Automations.Where(AutomationRun.Rule).AnyAsync(row => row.Id == automation.Id);
        var loaded = await db.Automations.AsNoTracking().Include(row => row.Holds).SingleAsync(row => row.Id == automation.Id);

        queried.Should().Be(runs);
        AutomationRun.RunsNow(loaded).Should().Be(runs);
    }
}
