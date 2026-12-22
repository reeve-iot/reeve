using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Fires;

internal static class FireSeed
{
    public static async Task<Workflow> WorkflowAsync(
        ReeveDbContext db, Guid owner, string? definition = null, WorkflowMode mode = WorkflowMode.Parallel)
    {
        var now = DateTimeOffset.UtcNow;
        await db.SeedUserAsync(owner);
        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), "Porch light", null, definition ?? SeededWorkflow.StartOnly, null, null, true, owner, now);
        workflow.ConfigureConcurrency(
            mode, maxConcurrentRuns: mode == WorkflowMode.Parallel ? 8 : 1, maxQueuedRuns: 0, WorkflowOverflowBehavior.Drop, now);
        await db.SeedWorkflowAsync(workflow);
        return workflow;
    }

    public static async Task<AutomationTrigger> TriggerAsync(
        ReeveDbContext db, Workflow workflow, string triggerTypeId, string configurationJson)
    {
        var now = DateTimeOffset.UtcNow;
        var automation = new Automation(
            Guid.NewGuid(), "Porch light", null, workflow.Id, null, true, false, workflow.CreatedByUserId, now);
        db.Automations.Add(automation);
        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, triggerTypeId, configurationJson, true, now);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();
        return trigger;
    }
}
