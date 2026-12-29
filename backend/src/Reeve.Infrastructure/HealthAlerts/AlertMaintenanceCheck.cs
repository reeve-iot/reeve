using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Alerts;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed class AlertMaintenanceCheck(EfAlertRegistry registry, IConfigView<OpenAlertState> openAlerts, ISystemClock clock)
    : IHealthAlertCheck
{
    public string Name => "Alert maintenance";

    public TimeSpan Every => TimeSpan.FromMinutes(1);

    public Task RunAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        return openAlerts.TryGet()?.NextSnoozeEndUtc <= now ? registry.ExpireSnoozesAsync(now, cancellationToken) : Task.CompletedTask;
    }
}

internal sealed class AlertPurgeCheck(EfAlertRegistry registry, IOptions<AlertRetentionOptions> options, ISystemClock clock)
    : IHealthAlertCheck
{
    public string Name => "Alert purge";

    public TimeSpan Every => TimeSpan.FromHours(1);

    public Task RunAsync(CancellationToken cancellationToken) =>
        registry.PurgeAsync(options.Value.Retention, clock.UtcNow, cancellationToken);
}
