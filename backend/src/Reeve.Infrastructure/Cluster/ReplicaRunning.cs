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

    public static readonly TimeSpan FencedAgreementGrace = TimeSpan.FromMinutes(5);

    public static bool CountsForAgreement(ClusterMemberStatus? member, DateTimeOffset readAt) =>
        IsRunning(member) && !(member is { State: "fenced" } && readAt - member.LeaseExpiresAt > FencedAgreementGrace);

    public static readonly TimeSpan DepartureGrace = FencedAgreementGrace;

    public static bool HasLeft(ClusterMemberStatus member, DateTimeOffset readAt) =>
        member is { State: "draining", LeaseValid: false } && readAt - member.LeaseExpiresAt > DepartureGrace;

    public static IReadOnlyList<string> RunningPeers(ClusterStatusRead roster, string localReplicaId) =>
        roster.Members
            .Where(member => !string.Equals(member.ReplicaId, localReplicaId, StringComparison.Ordinal) && IsRunning(member))
            .Select(member => member.ReplicaId)
            .ToArray();
}
