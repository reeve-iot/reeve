using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Clock;

internal static class ClockSeed
{
    internal static readonly DateTimeOffset Noon = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    internal static readonly DateTimeOffset LongAgo = Noon.AddDays(-30);

    internal static Task<AutomationTrigger> CronAsync(
        ReeveDbContext db, string expression, bool isEnabled = true, bool isAutomationEnabled = true) =>
        TriggerAsync(db, "Cron", $$"""{"cronExpression":"{{expression}}"}""", isEnabled, isAutomationEnabled);

    internal static Task<AutomationTrigger> SunsetAsync(ReeveDbContext db) =>
        TriggerAsync(db, "Sun", """{"event":"Sunset"}""", isEnabled: true, isAutomationEnabled: true);

    private static async Task<AutomationTrigger> TriggerAsync(
        ReeveDbContext db, string triggerType, string configuration, bool isEnabled, bool isAutomationEnabled)
    {
        var owner = Guid.NewGuid();
        db.SeedUser(owner);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Porch light", null, "{}", null, null, true, owner, LongAgo);
        db.SeedWorkflow(workflow);
        var automation = new Automation(
            Guid.NewGuid(), "Porch light", null, workflow.Id, null, isAutomationEnabled, false, owner, LongAgo);
        db.Automations.Add(automation);
        var trigger = new AutomationTrigger(
            Guid.NewGuid(), automation.Id, triggerType, configuration, isEnabled, LongAgo);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();
        return trigger;
    }

    internal static async Task HoldAsync(ReeveDbContext db, Guid automationId)
    {
        db.AutomationHolds.Add(new AutomationHold(automationId, AutomationDisabledReasons.DeviceModel, null, LongAgo));
        await db.SaveChangesAsync();
    }
}
