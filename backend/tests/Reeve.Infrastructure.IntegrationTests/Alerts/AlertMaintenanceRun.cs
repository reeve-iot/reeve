using Reeve.Infrastructure.Alerts;

namespace Reeve.Infrastructure.IntegrationTests.Alerts;

internal static class AlertMaintenanceRun
{
    public static async Task<(int SnoozesExpired, int AlertsPurged)> RunMaintenanceAsync(
        this EfAlertRegistry registry, TimeSpan retention, DateTimeOffset now) =>
        (await registry.ExpireSnoozesAsync(now), await registry.PurgeAsync(retention, now));
}
