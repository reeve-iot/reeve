using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster;

public static class ReplicaCounted
{
    public static bool IsCounted(ClusterMemberStatus member) =>
        member.LeaseValid && member.State is not ("fenced" or "draining");
}
