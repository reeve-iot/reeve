using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolAssignCodes
{
    public const string TypeNotFound = "assign_type_not_found";

    public const string Forbidden = "assign_forbidden";

    public static Exception Refusal(PooledPluginCallException exception, string pluginTypeId, string poolId, string hostReplicaId) => exception.Code switch
    {
        PoolAssignmentRefusals.TypeNotOfferedCode or PoolAssignmentRefusals.TypeNotPooledCode or PoolAssignmentRefusals.PoolUnknownCode
            or PoolAssignmentRefusals.PoolNotConnectedCode or PoolAssignmentRefusals.PoolNotAnsweringCode
            or PoolAssignmentRefusals.VerificationRefusedCode or PoolAssignmentRefusals.AssignmentChangedCode
            or PoolAssignmentRefusals.PoolInGraceCode or PoolAssignmentRefusals.NotPoolHostCode
            or PoolAssignmentRefusals.EgressProxyNotConfiguredCode or FeatureManagedException.ErrorCode
            or CapabilitySwitchedOffException.ErrorCode => new PoolAssignmentRefusedException(exception.Code, exception.Message),
        TypeNotFound => new PluginTypeNotFoundException(pluginTypeId),
        Forbidden => new UnauthorizedAccessException(exception.Message),
        PluginFilesUnreadableException.Code => new PluginFilesUnreadableException(exception.Message),
        _ when PoolAssignmentRefusals.IsForwardRefusal(exception.Code) => new PoolAssignmentRefusedException(exception.Code, exception.Message),
        _ => PoolAssignmentRefusals.Unconfirmed(pluginTypeId, poolId, hostReplicaId),
    };
}
