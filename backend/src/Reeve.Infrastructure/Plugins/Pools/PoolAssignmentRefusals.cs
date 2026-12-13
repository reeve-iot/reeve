using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools;

public static class PoolAssignmentRefusals
{
    public const string TypeNotOfferedCode = "type_not_offered";
    public const string TypeNotPooledCode = "type_not_pooled";
    public const string PoolUnknownCode = "pool_unknown";
    public const string PoolNotConnectedCode = "pool_not_connected";
    public const string PoolNotAnsweringCode = "pool_not_answering";
    public const string VerificationRefusedCode = "verification_refused";
    public const string AssignmentChangedCode = "assignment_changed";
    public const string PoolInGraceCode = "pool_in_grace";
    public const string NotPoolHostCode = PoolHostRefusal.Code;
    public const string EgressProxyNotConfiguredCode = PooledCallFailures.EgressProxyNotConfigured;
    public const string AssignmentUnconfirmedCode = "assignment_unconfirmed";
    public const string ForwardRequestTooLargeCode = PoolTypeForwardCodes.RequestTooLarge;

    public static bool IsForwardRefusal(string code) =>
        code is PoolForwardCodes.NotHost or PoolForwardCodes.HostFenced or PoolForwardCodes.BuildMismatch
            or PoolForwardCodes.NotTaken or PoolForwardCodes.Refused or ForwardRequestTooLargeCode;

    public static PoolAssignmentRefusedException Unconfirmed(string pluginTypeId, string poolId, string hostReplicaId) =>
        new(AssignmentUnconfirmedCode, $"The assignment of the plugin type '{pluginTypeId}' to the pool '{poolId}' by replica '{hostReplicaId}', which hosts the pool, was not confirmed. It may have been assigned; read the pool list before you try again.");

    public static PoolAssignmentRefusedException TypeNotOffered(string pluginTypeId, string installedVersion) =>
        new(TypeNotOfferedCode, $"The plugin type '{pluginTypeId}' is installed at version {installedVersion}, but this host does not offer that release. The type's registration record and its instances say why.");

    public static PoolAssignmentRefusedException TypeNotPooled(string pluginTypeId, string poolId) =>
        new(TypeNotPooledCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': it is not a native type that runs in a pool.");

    public static PoolAssignmentRefusedException PoolUnknown(string pluginTypeId, string poolId) =>
        new(PoolUnknownCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': no such pool is registered.");

    public static PoolAssignmentRefusedException PoolNotConnected(string pluginTypeId, string poolId, string absence, bool connects) =>
        new(PoolNotConnectedCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': the pool is {absence}. {AdviceFor(connects)}");

    private static string AdviceFor(bool connects) =>
        connects ? "Start the pool and try again." : "Try again when it runs.";

    public static PoolAssignmentRefusedException NotPoolHost(PoolHostRefusal refusal) => new(NotPoolHostCode, refusal.Message);

    public static PoolAssignmentRefusedException PoolNotAnswering(string pluginTypeId, string poolId, string problem) =>
        new(PoolNotAnsweringCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': the pool could not complete the verification. {problem} Nothing was changed; try again.");

    public static PoolAssignmentRefusedException VerificationRefused(string pluginTypeId, string poolId, string problem) =>
        new(VerificationRefusedCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': {problem}");

    public static PoolAssignmentRefusedException AssignmentChanged(string pluginTypeId, string poolId) =>
        new(AssignmentChangedCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': another request changed its assignment at the same moment. Nothing was changed by this request; read the assignment and try again.");

    public static PoolAssignmentRefusedException PoolInGrace(string poolId, TimeSpan grace) =>
        new(PoolInGraceCode, $"The pool '{poolId}' lost its session; its instances are freed {grace.TotalSeconds:0} seconds after that. Try again then.");

    public static PoolAssignmentRefusedException EgressProxyNotConfigured(string pluginTypeId, string poolId) =>
        new(EgressProxyNotConfiguredCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': it uses network egress, the pool connects from outside, and no egress proxy address is configured for such pools (Plugins:Pools:EgressProxy). Nothing was changed; set the section, restart the backend and try again.");
}
