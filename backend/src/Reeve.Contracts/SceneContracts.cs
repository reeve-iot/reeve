using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public sealed record SceneSummaryResponse(
    Guid Id,
    string Name,
    string? Description,
    string? Icon,
    string? Color,
    bool IsEnabled,
    int ActionCount,
    DateTimeOffset? LastActivatedAtUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc)
{
    public int ModelFindingCount { get; init; }

    public int ModelWarningCount { get; init; }

    /// <summary>Actions whose device no longer exists; they stay on the scene and are skipped on activation.</summary>
    public int MissingDeviceActionCount { get; init; }
}

public sealed record SceneResponse(
    Guid Id,
    string Name,
    string? Description,
    string? Icon,
    string? Color,
    bool IsEnabled,
    bool BypassExecutorPermissions,
    DateTimeOffset? LastActivatedAtUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyCollection<SceneDeviceActionResponse> Actions,
    int ModelFindingCount = 0)
{
    public int ModelWarningCount { get; init; }
}

/// <summary>One per-device target action of a scene. <c>CapabilityKey</c> is the canonical capability key
/// (never a vendor key); <c>TargetValueJson</c> is the kind-tagged canonical <c>DeviceCommandValue</c> applied on activation.</summary>
public sealed record SceneDeviceActionResponse(
    Guid Id,
    Guid SceneId,
    Guid DeviceId,
    string? DeviceFriendlyName,
    string CapabilityKey,
    string TargetValueJson,
    DateTimeOffset CreatedAtUtc)
{
    /// <summary>The device was removed; the action is kept so the scene shows what it lost.</summary>
    public bool DeviceMissing { get; init; }
}

public sealed record CreateSceneRequest(
    [Required][StringLength(200)][NoControlCharacters] string Name,
    [StringLength(1000)][NoControlCharacters(AllowLineBreaks = true)] string? Description,
    [StringLength(64)][NoControlCharacters] string? Icon,
    [StringLength(64)][NoControlCharacters] string? Color,
    bool IsEnabled,
    IReadOnlyCollection<CreateSceneDeviceActionRequest> Actions,
    bool BypassExecutorPermissions = false);

public sealed record UpdateSceneRequest(
    [Required][StringLength(200)][NoControlCharacters] string Name,
    [StringLength(1000)][NoControlCharacters(AllowLineBreaks = true)] string? Description,
    [StringLength(64)][NoControlCharacters] string? Icon,
    [StringLength(64)][NoControlCharacters] string? Color,
    bool IsEnabled,
    IReadOnlyCollection<CreateSceneDeviceActionRequest> Actions,
    [property: JsonRequired] bool BypassExecutorPermissions);

/// <summary>A single canonical per-device target action to persist on a scene. <c>CapabilityKey</c> is the
/// canonical key (never vendor); <c>TargetValueJson</c> is validated well-formed/kind-consistent and stored normalised.</summary>
public sealed record CreateSceneDeviceActionRequest(
    Guid DeviceId,
    [StringLength(256)] [NoControlCharacters] string CapabilityKey,
    [UnboundedText("free-form JSON payload")] string TargetValueJson);

public sealed record SetSceneEnabledRequest(bool IsEnabled);

/// <summary>The result of activating a scene: how many device actions were delivered to their devices and which were
/// skipped. Fail-soft per action — a single malformed/rejected action does not abort the rest of the scene.</summary>
public sealed record SceneActivationResult(
    int DispatchedActionCount,
    IReadOnlyCollection<SkippedSceneAction> SkippedActions);

/// <summary>The reason a scene action could not be applied during activation (see <see cref="SkippedSceneAction"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SkippedSceneActionReason>))]
public enum SkippedSceneActionReason
{
    /// <summary>The stored canonical value JSON was missing, malformed, or carried no resolvable/kind-consistent value.</summary>
    UnparseableValue,

    /// <summary>The canonical command was rejected by per-instance descriptor/catalog validation (e.g. unknown key, out-of-range, kind mismatch).</summary>
    ValidationRejected,

    /// <summary>The target device's plugin has not been migrated to the canonical (typed) command path.</summary>
    TypedCommandsNotSupported,

    /// <summary>The target device no longer exists.</summary>
    DeviceNotFound,

    /// <summary>The activating user is not allowed to command the target device.</summary>
    DeviceAccessDenied,

    /// <summary>The target device's plugin did not answer the command in time.</summary>
    DeviceTimeout,

    /// <summary>The target device has no active source (every source is offline), so nothing was sent.</summary>
    DeviceOffline,

    /// <summary>The target device's plugin reported the command failed, so it was not carried out: not delivered, or
    /// refused by the device or vendor. The skip carries the plugin's reason.</summary>
    CommandFailed,
}

/// <summary>A scene action skipped during <see cref="SceneActivationResult">activation</see>; <c>Code</c> is the named
/// target code (<see cref="Reeve.Contracts.Devices.DeviceModelFindingCodes"/>) when the target was refused, else null.</summary>
public sealed record SkippedSceneAction(
    Guid DeviceId,
    string CapabilityKey,
    SkippedSceneActionReason Reason,
    string? Detail,
    string? Code = null);

public sealed record SceneDefinitionRequest(
    IReadOnlyCollection<Guid> LogicalDeviceIds);

public sealed record SceneDefinitionResponse(
    IReadOnlyCollection<CreateSceneDeviceActionRequest> Actions);
