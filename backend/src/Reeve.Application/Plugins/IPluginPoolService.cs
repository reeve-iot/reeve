using Reeve.Application.Configuration;

namespace Reeve.Application.Plugins;

public interface IPluginPoolService
{
    Task AssignAsync(
        Guid actorUserId, string pluginTypeId, string poolId,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<PluginPoolCreated> CreateAsync(
        Guid actorUserId, string? poolId, string? name, int? requiredProcesses = null,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task UpdateAsync(Guid actorUserId, string poolId, int? requiredProcesses, CancellationToken cancellationToken = default);

    Task<string> RotateTokenAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PluginPoolView>> ListAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PluginPoolTypeView>> ListUnplacedAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task SetDefaultAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default);

    Task ClearDefaultAsync(Guid actorUserId, string poolId, CancellationToken cancellationToken = default);
}

public sealed record PluginPoolView(
    string Id, string Name, bool ConnectsFromOutside, bool Connected, DateTimeOffset? Since, Guid? ReplicaId,
    string? Build, IReadOnlyList<PluginPoolTypeView> Types, int RequiredProcesses = 1, string? HostReplicaId = null, bool IsDefault = false);

public sealed record PluginPoolTypeView(string PluginTypeId, string? DisplayName, IReadOnlyList<PluginPoolInstanceView> Instances);

public sealed record PluginPoolInstanceView(Guid InstanceId, string Name, bool Enabled, string? RunningPoolId, string? MoveRefusal);

public sealed record PluginPoolCreated(PluginPoolView Pool, string Token)
{
    public override string ToString() => $"PluginPoolCreated {{ Pool = {Pool} }}";
}

public sealed class PluginPoolRefusedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class PoolAssignmentRefusedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class PluginFilesUnreadableException(string message) : Exception(message)
{
    public const string Code = "plugin_files_unreadable";
}
