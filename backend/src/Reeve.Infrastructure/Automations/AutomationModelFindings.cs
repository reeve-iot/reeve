using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations;

internal sealed class AutomationModelFindings(
    WorkflowDbContext workflowDb,
    IBusinessEvents events,
    ISystemClock clock,
    ILogger<AutomationModelFindings> logger) : IFollow<DeviceModelChanged>
{
    private const string AutomationObjectType = "automation";
    private const string WorkflowObjectType = "workflow";

    public async Task HandleAsync(DeviceModelChanged happened, IEventContext context, CancellationToken ct)
    {
        var db = context.Database;
        var now = clock.UtcNow;
        var affected = await new ModelChangeFindings(db, events, logger).SettleAsync(
            [new AutomationTriggerReferenceSource(db), new AutomationInputReferenceSource(db, workflowDb),
                new WorkflowReferenceSource(db, workflowDb)],
            happened, now, ct);
        if (affected.Count == 0) return;
        var closures = await WorkflowClosureLookup.LoadAsync(db, ct);
        await AutomationHoldSettlement.SettleAsync(db, events, await AutomationIdsOfAsync(db, affected, closures, ct),
            HoldSettling.PlaceAndLift, now, ct, closures);
    }

    internal static async Task<List<Guid>> AutomationIdsOfAsync(ReeveDbContext db, IReadOnlyCollection<FindingObject> affected,
        WorkflowClosureLookup closures, CancellationToken ct)
    {
        var automationIds = affected.Where(item => item.ObjectType == AutomationObjectType).Select(item => item.ObjectId).ToArray();
        var workflowIds = affected.Where(item => item.ObjectType == WorkflowObjectType).Select(item => item.ObjectId).ToArray();
        var viaWorkflows = await AutomationModelBlock.AutomationIdsOfWorkflowsAsync(db, workflowIds, closures, ct);
        var direct = await db.Automations.AsNoTracking().Where(automation => automationIds.Contains(automation.Id))
            .Select(automation => automation.Id).ToListAsync(ct);
        return viaWorkflows.Union(direct).ToList();
    }
}
