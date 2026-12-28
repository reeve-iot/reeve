using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Plugins;

public interface IPluginPoolService
{
    Task AssignAsync(
        Guid actorUserId, string pluginTypeId, string poolId,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<PluginPoolView> DeployAsync(
        Guid actorUserId, PluginPoolDeployRequest request, CancellationToken cancellationToken = default);

    Task UpdateAsync(
        Guid actorUserId, string poolId, int? requiredProcesses, int? replicas = null, CancellationToken cancellationToken = default);

    Task<int> SpreadAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default);

    Task RotateTokenAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PluginPoolView>> ListAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<PluginPoolDetailsView> GetDetailsAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PluginPoolTypeView>> ListUnplacedAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task SetDefaultAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default);

    Task ClearDefaultAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default);
}

public sealed record PluginPoolView(
    string Id, string Name, bool Connected, DateTimeOffset? Since,
    string? Build, IReadOnlyList<PluginPoolTypeView> Types, int RequiredProcesses = 1, bool IsDefault = false,
    Guid? ApplicationId = null, int Replicas = 1, int? ActiveReplicas = null, string? Python = null);

public sealed record PluginPoolTypeView(
    string PluginTypeId, string? DisplayName, IReadOnlyList<PluginPoolInstanceView> Instances,
    string? Python = null, string? PythonRefusal = null);

public sealed record PluginPoolInstanceView(Guid InstanceId, string Name, bool Enabled, string? RunningPoolId);

public sealed record PluginPoolDetailsView(
    PluginPoolView Pool, IReadOnlyList<PluginPoolReplicaView>? Replicas, IReadOnlyList<PluginPoolDetailInstanceView> Instances,
    bool StatesReadable, bool PlacementReadable);

public sealed record PluginPoolReplicaView(
    string Key, string HostName, PluginPoolReplicaState State, string? Build, DateTimeOffset StartedAt, DateTimeOffset LastSeenAt);

public sealed record PluginPoolDetailInstanceView(
    Guid InstanceId, string Name, string PluginTypeId, bool Enabled, PluginPoolInstanceState? State,
    string? HealthStatus, string? HealthMessage, string? FaultCode, string? FaultMessage, string? ReplicaKey,
    int? FailedStarts = null, DateTimeOffset? NextStartAt = null);

public sealed class PluginPoolRefusedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class PoolAssignmentRefusedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class PluginFilesUnreadableException(string message, Exception? innerException = null) : Exception(message, innerException)
{
    public const string Code = "plugin_files_unreadable";
}
