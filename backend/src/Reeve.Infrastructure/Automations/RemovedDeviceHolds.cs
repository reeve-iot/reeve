using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelFindings;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations;

internal sealed class RemovedDeviceHolds(WorkflowDbContext workflowDb, IBusinessEvents events, ISystemClock clock)
    : IFollow<DeviceRemoved>
{
    public async Task HandleAsync(DeviceRemoved happened, IEventContext context, CancellationToken ct)
    {
        var db = context.Database;
        await DeviceModelLock.TakeAsync(db, ct);
        var automations = await ObjectMentions.AutomationsAsync(db, workflowDb, happened.Ids(), ct);
        if (automations.Length == 0) return;
        var names = happened.Devices.ToDictionary(device => device.Id, device => device.Name);
        var now = clock.UtcNow;
        await AutomationHoldSettlement.SettleAsync(db, events, automations, HoldSettling.PlaceAndLift, now, ct,
            nameOf: names.GetValueOrDefault);
        await MissingReferenceNotes.NoteAsync(db, workflowDb, events, HomeObjectKind.Automation, automations, now, ct);
    }
}
