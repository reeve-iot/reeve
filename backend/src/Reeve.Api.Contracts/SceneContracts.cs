using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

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

public sealed record SceneDefinitionRequest(
    IReadOnlyCollection<Guid> LogicalDeviceIds);

public sealed record SceneDefinitionResponse(
    IReadOnlyCollection<CreateSceneDeviceActionRequest> Actions);
