using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class AutomationHoldSweep(
    ReeveDbContext db,
    IDeviceModelAlerts alerts,
    IConfigView<DeviceState> devices,
    ISystemClock clock)
{
    public async Task<IReadOnlyList<HoldChange>> RunAsync(CancellationToken cancellationToken)
    {
        var ids = await db.Automations.AsNoTracking().Select(automation => automation.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var pending = (await AutomationHoldSettlement.PlanAsync(db, ids, HoldSettling.PlaceAndLift, cancellationToken, null, NameOf)
                .ConfigureAwait(false))
            .Where(plan => plan.HasWork).Select(plan => plan.Automation.Id).ToArray();
        var changes = await AutomationHoldSettlement
            .SettleLockingClosureAsync(db, pending, HoldSettling.PlaceAndLift, clock.UtcNow, cancellationToken, NameOf).ConfigureAwait(false);
        await alerts.AutomationHoldsChangedAsync(changes, null, cancellationToken).ConfigureAwait(false);
        return changes;
    }

    private string? NameOf(Guid deviceId) => devices.TryGet()?.LastNameOf(deviceId);
}
