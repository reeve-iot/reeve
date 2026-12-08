using Reeve.Application.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools;

public static class PoolAssignmentRefusals
{
    public const string TypeNotPooledCode = "type_not_pooled";
    public const string PoolUnknownCode = "pool_unknown";
    public const string PoolNotConnectedCode = "pool_not_connected";
    public const string PoolNotAnsweringCode = "pool_not_answering";
    public const string VerificationRefusedCode = "verification_refused";
    public const string AssignmentChangedCode = "assignment_changed";

    public static PoolAssignmentRefusedException TypeNotPooled(string pluginTypeId, string poolId) =>
        new(TypeNotPooledCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': it is not a native type that runs in a pool.");

    public static PoolAssignmentRefusedException PoolUnknown(string pluginTypeId, string poolId) =>
        new(PoolUnknownCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': no such pool is registered.");

    public static PoolAssignmentRefusedException PoolNotConnected(string pluginTypeId, string poolId) =>
        new(PoolNotConnectedCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': the pool is not connected. Start the pool and try again.");

    public static PoolAssignmentRefusedException PoolNotAnswering(string pluginTypeId, string poolId, string problem) =>
        new(PoolNotAnsweringCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': the pool could not complete the verification. {problem} Nothing was changed; try again.");

    public static PoolAssignmentRefusedException VerificationRefused(string pluginTypeId, string poolId, string problem) =>
        new(VerificationRefusedCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': {problem}");

    public static PoolAssignmentRefusedException AssignmentChanged(string pluginTypeId, string poolId) =>
        new(AssignmentChangedCode, $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}': another request changed its assignment at the same moment. Nothing was changed by this request; read the assignment and try again.");
}
