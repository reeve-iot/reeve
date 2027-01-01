using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed class RemovedDeviceAlerts(EfAlertRegistry alerts, ISystemClock clock) : IFollow<DeviceRemoved>
{
    public async Task HandleAsync(DeviceRemoved happened, IEventContext context, CancellationToken ct)
    {
        var cleared = await alerts.ClearWithinAsync(
            [.. happened.DeviceIds.Select(id => DeviceModelAlerts.FingerprintOfDevice(id).Hash)], clock.UtcNow, ct);
        context.AfterCommit(_ => alerts.AnnounceAsync(cleared));
    }
}
