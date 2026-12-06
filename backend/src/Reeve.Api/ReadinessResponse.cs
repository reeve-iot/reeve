using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Reeve.Cluster;
using Reeve.Infrastructure.HealthChecks;

namespace Reeve.Api;

internal static class ReadinessResponse
{
    internal const string ClusterCheck = "reeve-cluster";

    private const string ExpectedUnreadyItem = "Reeve.ExpectedUnready";
    private const string SafeModeOnlyItem = "Reeve.SafeModeOnly";

    internal static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Items[ExpectedUnreadyItem] = PhaseAlone(report);
        context.Response.ContentType = "text/plain";
        return context.Response.WriteAsync(report.Status.ToString(), context.RequestAborted);
    }

    internal static void MarkDetails(HttpContext context, HealthReport report) => context.Items[SafeModeOnlyItem] = SafeModeAlone(report);

    internal static bool IsExpectedUnready(HttpContext context) =>
        context.Response.StatusCode == StatusCodes.Status503ServiceUnavailable
        && (context.Request.Path.StartsWithSegments("/health/ready") && context.Items.TryGetValue(ExpectedUnreadyItem, out var ready) && ready is true
            || context.Request.Path.StartsWithSegments("/health/details") && context.Items.TryGetValue(SafeModeOnlyItem, out var details) && details is true);

    private static bool PhaseAlone(HealthReport report)
    {
        var safeModeOnly = report.Entries.TryGetValue(SafeModeReadinessCheck.Name, out var safeMode)
            && safeMode.Status == HealthStatus.Unhealthy;

        if (!report.Entries.TryGetValue(ClusterCheck, out var cluster)
            || report.Entries.Any(e => e.Key != ClusterCheck && e.Key != SafeModeReadinessCheck.Name && e.Value.Status != HealthStatus.Healthy)
            || !cluster.Data.TryGetValue("phase", out var phase)
            || !Enum.TryParse<ReplicaPhase>(phase as string, out var parsed)
            || cluster.Data.Keys.Any(k => k != "phase"))
        {
            return false;
        }

        return parsed is ReplicaPhase.Starting or ReplicaPhase.Loading or ReplicaPhase.CatchingUp or ReplicaPhase.Activated
                or ReplicaPhase.Draining or ReplicaPhase.Exited
            || (safeModeOnly && parsed is ReplicaPhase.Serving && cluster.Status == HealthStatus.Healthy);
    }

    private static bool SafeModeAlone(HealthReport report) =>
        report.Entries.TryGetValue(SafeModeReadinessCheck.Name, out var safeMode) && safeMode.Status == HealthStatus.Unhealthy
        && report.Entries.All(e => e.Key == SafeModeReadinessCheck.Name || e.Value.Status != HealthStatus.Unhealthy);
}
