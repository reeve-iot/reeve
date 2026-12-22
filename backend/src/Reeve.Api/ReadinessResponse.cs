using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Reeve.Cluster;

namespace Reeve.Api;

internal static class ReadinessResponse
{
    internal const string ClusterCheck = "reeve-cluster";
    internal const string HostCheck = "host";

    private const string ExpectedUnreadyItem = "Reeve.ExpectedUnready";

    internal static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Items[ExpectedUnreadyItem] = report.Status == HealthStatus.Unhealthy && report.Entries
            .Where(entry => entry.Value.Status != HealthStatus.Healthy)
            .All(entry => entry.Key == HostCheck || (entry.Key == ClusterCheck && StartsOrStops(entry.Value.Data)));
        context.Response.ContentType = "text/plain";
        return context.Response.WriteAsync(report.Status.ToString(), context.RequestAborted);
    }

    internal static bool IsExpectedUnready(HttpContext context) =>
        context.Response.StatusCode == StatusCodes.Status503ServiceUnavailable
        && context.Request.Path.StartsWithSegments("/health/ready")
        && context.Items.TryGetValue(ExpectedUnreadyItem, out var expected) && expected is true;

    private static bool StartsOrStops(IReadOnlyDictionary<string, object> cluster) =>
        cluster.Count == 1
        && cluster.TryGetValue("phase", out var phase)
        && Enum.TryParse<ReplicaPhase>(phase as string, out var parsed)
        && parsed is ReplicaPhase.Starting or ReplicaPhase.Loading or ReplicaPhase.CatchingUp or ReplicaPhase.Activated
            or ReplicaPhase.Draining or ReplicaPhase.Exited;
}
