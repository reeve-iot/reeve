using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Marks;

internal static class TriggerMarkSeed
{
    internal static readonly DateTimeOffset Moment = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    internal static async Task<IReadOnlyList<Guid>> TriggersAsync(ReeveDbContext db, params string[] triggerTypeIds)
    {
        var owner = Guid.NewGuid();
        db.SeedUser(owner);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Marked", null, "{}", null, null, true, owner, Moment);
        db.SeedWorkflow(workflow);
        var automation = new Automation(Guid.NewGuid(), "Marked", null, workflow.Id, null, true, false, owner, Moment);
        db.Automations.Add(automation);
        var triggers = triggerTypeIds
            .Select(type => new AutomationTrigger(Guid.NewGuid(), automation.Id, type, "{}", true, Moment))
            .ToList();
        db.AutomationTriggers.AddRange(triggers);
        await db.SaveChangesAsync();
        return [.. triggers.Select(trigger => trigger.Id)];
    }
}
