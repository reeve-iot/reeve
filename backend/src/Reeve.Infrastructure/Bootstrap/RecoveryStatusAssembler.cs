using Reeve.Application.Bootstrap;
using Reeve.Contracts;

namespace Reeve.Infrastructure.Bootstrap;

public static class RecoveryStatusAssembler
{
    public static RecoveryStatusResponse Build(
        string currentReplicaId,
        bool safeModeActive,
        string? safeModeReason,
        BootState fleetGlobal,
        IReadOnlyList<ReplicaBootStateRow> replicaRows,
        int autoEngageThreshold,
        IReadOnlyDictionary<string, bool>? runningSafeMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentReplicaId);
        ArgumentNullException.ThrowIfNull(fleetGlobal);
        ArgumentNullException.ThrowIfNull(replicaRows);

        var rows = replicaRows
            .Select(r => new RecoveryReplicaStatus(
                r.ReplicaId,
                IsCurrent: string.Equals(r.ReplicaId, currentReplicaId, StringComparison.Ordinal),
                r.ConsecutiveFailures,
                AtAutoEngageThreshold: autoEngageThreshold > 0 && r.ConsecutiveFailures >= autoEngageThreshold,
                r.LastSuccessfulBootUtc,
                r.LastFailureUtc,
                r.LastFailureReason,
                SafeModeOf(r.ReplicaId)))
            .ToList();

        if (!rows.Any(r => r.IsCurrent))
        {
            rows.Add(new RecoveryReplicaStatus(
                currentReplicaId,
                IsCurrent: true,
                ConsecutiveFailures: 0,
                AtAutoEngageThreshold: false,
                LastSuccessfulBootUtc: null,
                LastFailureUtc: null,
                LastFailureReason: null,
                SafeMode: safeModeActive));
        }

        return new RecoveryStatusResponse(
            SafeMode: safeModeActive,
            Reason: safeModeReason,
            ConsecutiveFailures: fleetGlobal.ConsecutiveFailures,
            LastSuccessfulBootUtc: fleetGlobal.LastSuccessfulBootUtc,
            LastFailureUtc: fleetGlobal.LastFailureUtc,
            LastFailureReason: fleetGlobal.LastFailureReason,
            ReplicaId: currentReplicaId,
            AutoEngageThreshold: autoEngageThreshold,
            Replicas: rows
                .OrderBy(r => r.ReplicaId, StringComparer.Ordinal)
                .ToList());

        bool? SafeModeOf(string replicaId) =>
            string.Equals(replicaId, currentReplicaId, StringComparison.Ordinal) ? safeModeActive
            : runningSafeMode is not null && runningSafeMode.TryGetValue(replicaId, out var reported) ? reported
            : null;
    }
}
