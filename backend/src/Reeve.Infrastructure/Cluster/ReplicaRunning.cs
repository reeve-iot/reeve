using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster;

public static class ReplicaRunning
{
    public static bool IsRunning(ClusterMemberStatus? member) => member switch
    {
        null => false,
        { State: "draining" } => false,
        { State: "joining" or "active", LeaseValid: false } => false,
        _ => true,
    };

    public static bool IsRunning(ClusterStatusRead roster, string replicaId) =>
        IsRunning(roster.Members.FirstOrDefault(member => string.Equals(member.ReplicaId, replicaId, StringComparison.Ordinal)));

    public static IReadOnlyList<string> RunningPeers(ClusterStatusRead roster, string localReplicaId) =>
        roster.Members
            .Where(member => !string.Equals(member.ReplicaId, localReplicaId, StringComparison.Ordinal) && IsRunning(member))
            .Select(member => member.ReplicaId)
            .ToArray();
}
