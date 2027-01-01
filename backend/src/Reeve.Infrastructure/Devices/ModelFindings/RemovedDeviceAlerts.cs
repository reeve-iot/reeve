using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed class RemovedDeviceAlerts(EfAlertRegistry alerts, ISystemClock clock) : IFollow<DeviceRemoved>
{
    public Task HandleAsync(DeviceRemoved happened, IEventContext context, CancellationToken ct) =>
        alerts.ClearWithinAsync(
            [.. happened.DeviceIds.Select(id => DeviceModelAlerts.FingerprintOfDevice(id).Hash)], clock.UtcNow, ct);
}
