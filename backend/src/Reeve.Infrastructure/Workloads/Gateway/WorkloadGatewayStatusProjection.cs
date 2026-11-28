using Reeve.Application.Workloads;
using Reeve.Domain.Workloads;

namespace Reeve.Infrastructure.Workloads.Gateway;

public static class WorkloadGatewayStatusProjection
{
    public static IReadOnlyList<WorkloadSessionDiagnostics> Visible(
        IEnumerable<WorkloadSessionDiagnostics> rows, IReadOnlySet<Guid> knownInstanceIds) =>
        [.. rows.Where(row => knownInstanceIds.Contains(row.InstanceId))];

    public static WorkloadGatewayStatusAggregate Aggregate(
        IReadOnlyCollection<WorkloadSessionDiagnostics> rows, DateTimeOffset nowUtc, TimeSpan recentWindow)
    {
        if (rows.Count == 0)
        {
            return WorkloadGatewayStatusAggregate.Empty;
        }

        var cutoffUtc = nowUtc - recentWindow;
        var failures = rows
            .Where(row => row.LastAttemptState.IsHandshakeFailure() && row.LastAttemptAtUtc is { } at && at >= cutoffUtc)
            .OrderByDescending(row => row.LastAttemptAtUtc)
            .Select(row => new WorkloadHandshakeFailureView(
                row.InstanceId,
                row.LastAttemptState,
                row.LastAttemptDetail,
                row.LastAttemptAtUtc,
                row.LastDisconnectCause,
                row.LastDisconnectAtUtc))
            .ToList();

        return new WorkloadGatewayStatusAggregate(
            RecentHandshakeFailures: failures,
            LastSeenConnectedCount: rows.Count(row => row.LastAttemptState == WorkloadSessionAttemptState.SessionLive),
            TotalInstancesWithDiagnostics: rows.Count);
    }
}
