using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <summary>Operator-facing description of a plugin type (loaded factory + catalog metadata).
/// <c>Verified</c> is computed server-side against <c>Plugins:VerifiedPublicKeys</c> — never settable from the manifest.
/// <c>RunsInPool</c> is true for a native type, which runs only in the pool it is placed in; <c>PoolId</c> is that pool
/// and is absent for a native type that is not placed, which does not run.</summary>
public sealed record PluginTypeResponse(
    string PluginTypeId,
    string DisplayName,
    string Description,
    string Category,
    int InstanceCount,
    bool IsLoaded,
    string? LoadError,
    IReadOnlyCollection<PluginConfigFieldResponse> ConfigurationSchema,
    bool SupportsConfigFlow = false,
    bool Verified = false,
    IReadOnlyList<RequestedPermissionDto>? RequestedPermissions = null,
    IReadOnlyList<string>? RequestedDeviceTypes = null,
    IReadOnlyList<string>? RequestedHosts = null,
    bool RequiresConsent = false,
    string? PoolId = null,
    bool RunsInPool = false);

/// <summary>One requested permission from a plugin type's manifest, for the install consent screen.
/// <c>Required</c> is a UI hint (the plugin won't function without it) — it never blocks install.</summary>
public sealed record RequestedPermissionDto(string Code, bool Required);

/// <summary>Signature status for a plugin instance, surfaced in the UI as a badge.</summary>
public enum PluginSignatureStatusDto
{
    Unknown = 0,
    Verified = 1,
    Unsigned = 2,
    VerificationFailed = 3,
}

/// <summary>A generic, backend-declared action the operator can take on a plugin instance, derived from
/// its runtime capabilities (not its plugin type id) — the frontend renders these with no per-plugin knowledge.</summary>
public sealed record PluginInstanceActionDescriptor(
    PluginInstanceActionKind Kind,
    string Label,
    IReadOnlyCollection<string> SupportedDeviceTypes,
    string? ActionId = null)
{
    public string? RequiredClientCapability { get; init; }
}

/// <summary>Kinds of generic per-instance actions the frontend knows how to render/dispatch.
/// Serialized as its string name (stable discriminator for the SPA), not its ordinal.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PluginInstanceActionKind
{
    /// <summary>Plugin implements a notification sink — offer a "send test notification" action.</summary>
    TestNotification = 0,

    /// <summary>Plugin exposes a multi-step instance action flow — offers a button that starts it via
    /// <c>POST /api/plugins/{instanceId}/actions/{actionId}/start</c>; <c>ActionId</c>/<c>Label</c> carry the identifier and button text.</summary>
    Flow = 2,
}

/// <summary>Operator-facing view of a configured plugin instance. The SHA fields (<c>LoadedAssemblySha256</c>,
/// <c>PendingAssemblySha256</c>, <c>UpdateAvailable</c>) are in-memory enrichments computed at render time — never persisted.</summary>
public sealed record PluginInstanceResponse(
    Guid Id,
    string PluginTypeId,
    string PluginDisplayName,
    string DisplayName,
    bool IsEnabled,
    string HealthStatus,
    DateTimeOffset? LastSuccessfulCheckAtUtc,
    string? HealthMessage,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyDictionary<string, string> Config,
    PluginSignatureStatusDto SignatureStatus = PluginSignatureStatusDto.Unknown,
    string? LoadedAssemblySha256 = null,
    string? PendingAssemblySha256 = null,
    bool UpdateAvailable = false,
    IReadOnlyCollection<PluginInstanceActionDescriptor>? InstanceActions = null,
    bool RequiresRestart = false,
    string? RestartReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyCollection<PluginViewDescriptorDto>? Views = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ManifestJson = null,
    string? InstalledVersion = null,
    string? HealthReplicaId = null,
    string? HostUpgradeReason = null,
    string? ArtifactRejectedReason = null,
    string? ReplicaId = null,
    bool WaitingForSecret = false,
    string? SecretWaitReason = null)
{
    /// <summary>The serving replica's (<see cref="ReplicaId"/>) own live plugin report, for confirming an action taken on
    /// that replica.</summary>
    public string? ReplicaHealthStatus { get; init; }

    /// <summary>The message of <see cref="ReplicaHealthStatus"/>.</summary>
    public string? ReplicaHealthMessage { get; init; }

    /// <summary>When the replica named by <see cref="HealthReplicaId"/> published the health this response shows; null
    /// when the health was read live on the serving replica or no replica is named.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ReportedAtUtc { get; init; }

    /// <summary>When a delete of this instance began and has not finished; null for an instance that is not being deleted.
    /// Such an instance is disabled and refuses enabling, reloading and updating until a retried delete removes it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? DeletingSinceUtc { get; init; }

    /// <summary>Why the last delete attempt did not finish; null while none has failed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeletionCause { get; init; }

    /// <summary>The hosts this instance may reach because the owner typed them into config fields that a granted
    /// <c>config:{field}:{mode}</c> host token reads. Filled on the single-instance read only; null elsewhere.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyCollection<PluginInstanceConfigHostDto>? ConfigHosts { get; init; }
}

/// <summary>One host an instance may reach through a config field: the field it was read from, the host name or IP
/// literal (IPv6 without brackets), and the only port allowed, or null for any port.</summary>
public sealed record PluginInstanceConfigHostDto(string Field, string Host, int? Port);

/// <summary>A generic, plugin-declared view available on a live instance, surfaced on
/// <see cref="PluginInstanceResponse.Views"/> — fetched on demand via <c>GET /api/plugins/instances/{id}/views/{viewId}</c>.</summary>
public sealed record PluginViewDescriptorDto(string ViewId, string Label);

/// <summary>Response body for <c>GET /api/plugins/instances/{id:guid}/views/{viewId}</c>. <see cref="Content"/>
/// is null only in the degenerate case — the host returns 404 rather than a null-content body when a view can't be built.</summary>
public sealed record PluginViewResponse(
    Guid InstanceId,
    string ViewId,
    string? Label,
    PluginViewContentDto? Content);

/// <summary>The server-driven content of a single plugin view. <see cref="ComponentKind"/> reuses the
/// diagnostics view's fixed kinds (<c>Markdown</c>|<c>KeyValue</c>|<c>Iframe</c>); <see cref="Payload"/> is renderer-specific.</summary>
public sealed record PluginViewContentDto(string ComponentKind, string Payload);

/// <summary>One aggregated sidebar navigation entry from a live plugin instance implementing
/// <c>IPluginNavigationProvider</c>, returned by <c>GET /api/plugins/navigation</c> — clicking it opens the plugin view via <c>GET /api/plugins/instances/{InstanceId}/views/{ViewId}</c>.</summary>
public sealed record PluginNavEntryResponse(
    Guid InstanceId,
    string PluginTypeId,
    string Label,
    string ViewId,
    string? Icon);

/// <summary>Preview data for the reload confirmation modal: loaded/pending SHA values, optional version
/// strings (may be null), and the logical devices transiently affected by the reload. <c>BuildKnown</c> is false when
/// the instance runs at another replica and that replica could not be asked now, so the two SHA values are unknown and
/// not absent.</summary>
public sealed record PluginReloadPreviewResponse(
    bool BuildKnown,
    string? LoadedSha,
    string? PendingSha,
    string? FromVersion,
    string? ToVersion,
    IReadOnlyCollection<AffectedDeviceDto> AffectedDevices);

/// <summary>A device that will be transiently offline during a plugin reload.</summary>
public sealed record AffectedDeviceDto(Guid Id, string DisplayName);

/// <summary>Install-time consent selection: the exact codes/types/hosts the operator granted (subset of
/// the type's requested set, validated server-side). Empty device-type list means all types; omitted means no grant is written.</summary>
public sealed record PluginGrantSelection(
    IReadOnlyList<string> GrantedCodes,
    IReadOnlyList<string> GrantedDeviceTypes,
    IReadOnlyList<string> GrantedHosts);

public sealed record CreatePluginInstanceRequest(
    [Required] [StringLength(256)] [NoControlCharacters] string PluginTypeId,
    [Required][StringLength(200)][NoControlCharacters] string DisplayName,
    bool IsEnabled,
    IReadOnlyDictionary<string, string> Config,
    PluginGrantSelection? Grant = null,
    IReadOnlyDictionary<string, string?>? DeploymentParameters = null);

public sealed record UpdatePluginInstanceRequest(
    [Required][StringLength(200)][NoControlCharacters] string DisplayName,
    bool? IsEnabled,
    IReadOnlyDictionary<string, string> Config);

public sealed record SetPluginInstanceEnabledRequest(bool IsEnabled);

public sealed record PluginReloadResponse(
    Guid InstanceId,
    string PluginTypeId,
    string ReplicaId,
    DateTimeOffset ReloadedAtUtc,
    string Message,
    DateTimeOffset? ReloadCompletedAtUtc = null);

/// <summary>Response body for <c>GET /api/plugins/diagnostics/iframe-allowlist</c>: the configured
/// <c>PluginDiagnostics:IframeAllowlist</c> values (trimmed, emptiness-filtered) that gate the <c>Iframe</c>-kind diagnostics view.</summary>
public sealed record PluginDiagnosticsIframeAllowlistResponse(IReadOnlyList<string> InstanceIds);

/// <summary>What uninstalling a plugin type did to its native workflow blocks on the replica that served it.
/// <c>Blocks</c> is <c>none</c> (no native blocks), <c>removed</c> (no live run used them), <c>kept</c> (live runs
/// still used them after the wait, listed in <c>Runs</c>; the blocks stay and starts that use them are refused until
/// the restart) or <c>ended</c> (the type was installed again during the wait).</summary>
public sealed record PluginUninstallResponse(string Blocks, IReadOnlyList<PluginUninstallLiveRunResponse> Runs)
{
    public string? Reason { get; init; }
}

/// <summary>A live run that still used an uninstalled plugin's blocks when the uninstall answered.</summary>
public sealed record PluginUninstallLiveRunResponse(Guid ExecutionId, Guid WorkflowId, string? WorkflowName, string Status);

/// <summary>What each counted replica did with a plugin type's workflow blocks, for <c>GET
/// /api/plugins/types/{pluginTypeId}/replica-outcomes</c>. The serving replica reads its own records; a peer's row comes
/// from the last runtime report it published, and <c>Reported</c> is false when none arrived (or the peer recorded nothing for
/// the type). <c>CensusFault</c> is set when the members could not be read: only the serving
/// replica is listed then.</summary>
public sealed record PluginReplicaOutcomesResponse(string PluginTypeId, IReadOnlyList<PluginReplicaOutcomeResponse> Replicas)
{
    public string? CensusFault { get; init; }
}

/// <summary>One replica's block outcomes for a plugin type: the last update's (<c>Update</c>) and the uninstall's
/// (<c>Uninstall</c>), each absent when the replica recorded none.</summary>
public sealed record PluginReplicaOutcomeResponse(string ReplicaId, bool IsServing, bool Reported)
{
    public PluginReplicaBlockUpdateResponse? Update { get; init; }

    public PluginReplicaBlockUninstallResponse? Uninstall { get; init; }
}

/// <summary>The block swap of the last update on one replica. <c>Result</c> is <c>swapped</c>, <c>afterRestart</c>
/// (a block changed shape) or <c>notSwapped</c> (the activation fell short); <c>Refused</c> names the ids another owner
/// holds.</summary>
public sealed record PluginReplicaBlockUpdateResponse(string? Version, string Result, string? Reason, IReadOnlyList<string> Refused);

/// <summary>The block retirement of an uninstall on one replica. <c>Result</c> is <c>waiting</c>, <c>removed</c>,
/// <c>kept</c> (<c>RunCount</c> live runs still used the blocks; they stay until the restart) or <c>ended</c>.</summary>
public sealed record PluginReplicaBlockUninstallResponse(string Result, int RunCount, string? Reason);
