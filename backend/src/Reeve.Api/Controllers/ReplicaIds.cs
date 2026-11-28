using Reeve.Application.Bootstrap;

namespace Reeve.Api.Controllers;

internal static class ReplicaIds
{
    public static string Self(IRecoveryReplicaIdentity recovery) => recovery.ReplicaId;

    public static bool IsSelf(string requestedId, IRecoveryReplicaIdentity recovery) =>
        string.Equals(requestedId, Self(recovery), StringComparison.Ordinal);
}
