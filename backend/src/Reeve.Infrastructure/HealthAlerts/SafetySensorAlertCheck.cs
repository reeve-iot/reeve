using Reeve.Application.Alerts;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed class SafetySensorAlertCheck(SafetySensorAlerts sensors, IAlertRegistry alerts) : IHealthAlertCheck
{
    public string Name => "Unreachable safety sensors";

    public TimeSpan Every => TimeSpan.FromSeconds(30);

    public Task RunAsync(CancellationToken cancellationToken) => sensors.RunAsync(alerts, cancellationToken);
}
