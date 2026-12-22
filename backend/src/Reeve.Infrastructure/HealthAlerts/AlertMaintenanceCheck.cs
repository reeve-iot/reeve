using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Alerts;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed class AlertMaintenanceCheck(EfAlertRegistry registry, IOptions<AlertRetentionOptions> options, ISystemClock clock)
    : IHealthAlertCheck
{
    public string Name => "Alert maintenance";

    public TimeSpan Every => TimeSpan.FromMinutes(1);

    public Task RunAsync(CancellationToken cancellationToken) =>
        registry.RunMaintenanceAsync(options.Value.Retention, clock.UtcNow, cancellationToken);
}
