using System.Text.Json.Serialization;

namespace Reeve.Contracts;

/// <summary>What an operation does with a plugin type.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PluginOperationKind>))]
public enum PluginOperationKind
{
    Install,
    Update,
    Uninstall,
}

/// <summary>How far an operation is. <c>Done</c> and <c>Failed</c> are final.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PluginOperationPhase>))]
public enum PluginOperationPhase
{
    Installing,
    CheckingInPool,
    UpdatingContainers,
    Done,
    Failed,
}

/// <summary>The latest install, update or uninstall of a plugin type. The operation runs while <c>FinishedUtc</c> is
/// absent, and no other operation of the type starts before it ends. <c>ReasonCode</c> and <c>Reason</c> say why a failed
/// one failed. <c>WorkloadUpdateIntentId</c> names the container update the operation waits for.</summary>
public sealed record PluginOperationDto(
    Guid Id,
    string PluginTypeId,
    PluginOperationKind Kind,
    PluginOperationPhase Phase,
    string? FromVersion,
    string? ToVersion,
    string? ReasonCode,
    string? Reason,
    DateTimeOffset StartedUtc,
    DateTimeOffset ChangedUtc,
    DateTimeOffset? FinishedUtc,
    Guid? WorkloadUpdateIntentId);
