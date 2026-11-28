using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Reeve.Api.IntegrationTests;

internal static class ClusterReadiness
{
    public const string CheckName = "reeve-cluster";

    public static async Task WaitUntilServingAsync(this IServiceProvider services)
    {
        var health = services.GetRequiredService<HealthCheckService>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        HealthReport report;
        while (true)
        {
            report = await health.CheckHealthAsync(registration => registration.Name == CheckName, deadline.Token);
            if (report.Status == HealthStatus.Healthy)
            {
                return;
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"The replica did not reach Serving: {report.Entries[CheckName].Description}");
            }
        }
    }
}
