using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Reeve.Api;

internal static class ReadinessResponse
{
    internal const string HostCheck = "host";

    private const string ExpectedUnreadyItem = "Reeve.ExpectedUnready";

    internal static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Items[ExpectedUnreadyItem] = report.Status == HealthStatus.Unhealthy && report.Entries
            .Where(entry => entry.Value.Status != HealthStatus.Healthy)
            .All(entry => entry.Key == HostCheck);
        context.Response.ContentType = "text/plain";
        return context.Response.WriteAsync(report.Status.ToString(), context.RequestAborted);
    }

    internal static bool IsExpectedUnready(HttpContext context) =>
        context.Response.StatusCode == StatusCodes.Status503ServiceUnavailable
        && context.Request.Path.StartsWithSegments("/health/ready")
        && context.Items.TryGetValue(ExpectedUnreadyItem, out var expected) && expected is true;
}
