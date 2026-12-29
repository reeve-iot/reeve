using Reeve.Infrastructure.Devices.MissingReferences;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed class DeviceKeptForMetersCheck(IDeviceKeptForMetersAlerts alerts) : IHealthAlertCheck
{
    public string Name => "Devices kept for meters";

    public TimeSpan Every => TimeSpan.FromSeconds(30);

    public Task RunAsync(CancellationToken cancellationToken) => alerts.ReconcileAsync(cancellationToken);
}
