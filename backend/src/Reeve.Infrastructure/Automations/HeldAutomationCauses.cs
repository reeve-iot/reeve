using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.Automations;

internal sealed class HeldAutomationCauses(IBusinessEvents events, ISystemClock clock) : IFollow<AutomationHoldCausesChanged>
{
    public async Task HandleAsync(AutomationHoldCausesChanged happened, IEventContext context, CancellationToken ct)
    {
        var db = context.Database;
        await DeviceModelLock.TakeAsync(db, ct);
        await AutomationHoldSettlement.SettleAsync(db, events, happened.AutomationIds, HoldSettling.PlaceAndLift, clock.UtcNow, ct);
    }
}
