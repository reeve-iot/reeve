using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Reeve.Contracts.Validation;
using ReeveWorkflow.Abstractions;

namespace Reeve.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateWorkflowRequest(
    [Required] [StringLength(200)] string Name,
    [StringLength(1000)] string? Description,
    [Required] [UnboundedText("free-form JSON payload")] string DefinitionJson,
    [UnboundedText("free-form JSON payload")] string? InputParametersJson,
    [UnboundedText("free-form JSON payload")] string? OutputParametersJson,
    IReadOnlyDictionary<string, string>? HostMetadata = null,
    int? ExecutionTimeoutSeconds = null,
    [UnboundedText("free-form JSON payload")] string? RetryPolicyJson = null,
    [StringLength(256)] [NoControlCharacters] string? Mode = null,
    int? MaxConcurrentRuns = null,
    int? MaxQueuedRuns = null,
    [StringLength(256)] [NoControlCharacters] string? OverflowBehavior = null)
{
    [UnboundedText("free-form JSON payload")]
    public string? CheckpointPolicyJson { get; init; }
}

/// <summary>Body of a debugger execute: the input parameters the run starts with, a JSON object keyed by parameter name.</summary>
public sealed record ExecuteDebugSessionRequest(
    [UnboundedText("free-form JSON payload")] string? InputParametersJson);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateWorkflowRequest(
    [Required] [StringLength(200)] string Name,
    [StringLength(1000)] string? Description,
    [Required] [UnboundedText("free-form JSON payload")] string DefinitionJson,
    [UnboundedText("free-form JSON payload")] string? InputParametersJson,
    [UnboundedText("free-form JSON payload")] string? OutputParametersJson,
    IReadOnlyDictionary<string, string>? HostMetadata = null,
    int? ExecutionTimeoutSeconds = null,
    [UnboundedText("free-form JSON payload")] string? RetryPolicyJson = null,
    [StringLength(2000)] [NoControlCharacters(AllowLineBreaks = true)] string? ChangeMessage = null,
    bool AutoPublish = true,
    [StringLength(256)] [NoControlCharacters] string? Mode = null,
    int? MaxConcurrentRuns = null,
    int? MaxQueuedRuns = null,
    [StringLength(256)] [NoControlCharacters] string? OverflowBehavior = null)
{
    [UnboundedText("free-form JSON payload")]
    public string? CheckpointPolicyJson { get; init; }

    public int? ExpectedRevision { get; init; }
}

public sealed record AutomationResponse(
    Guid Id,
    string Name,
    string? Description,
    Guid? FolderId,
    Guid WorkflowId,
    string WorkflowName,
    bool IsEnabled,
    bool IsDebugMode,
    Guid CreatedByUserId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string? InputParametersJson,
    IReadOnlyCollection<AutomationTriggerResponse> Triggers,
    string TriggerMatchMode = "Any",
    int ModelFindingCount = 0,
    bool ModelDisabled = false,
    string? DisabledReason = null,
    bool Repairable = false,
    string? DisabledDetail = null)
{
    public int ModelWarningCount { get; init; }

    /// <summary>Triggers, input bindings and workflow blocks that name a device or helper which no longer exists.</summary>
    public IReadOnlyList<MissingReferenceResponse> MissingReferences { get; init; } = [];
}

/// <param name="BrokenTriggerCount">Triggers referencing a device or helper that no longer exists. Carried on the summary
/// so the list can warn without fetching each automation in turn.</param>
public sealed record AutomationSummaryResponse(
    Guid Id,
    string Name,
    string? Description,
    Guid? FolderId,
    Guid WorkflowId,
    string WorkflowName,
    bool IsEnabled,
    bool IsDebugMode,
    int TriggerCount,
    DateTimeOffset UpdatedAtUtc,
    int BrokenTriggerCount = 0,
    string TriggerMatchMode = "Any",
    int ModelFindingCount = 0,
    bool ModelDisabled = false,
    string? DisabledReason = null)
{
    public int ModelWarningCount { get; init; }

    /// <summary>Places (triggers, inputs, workflow blocks) that name a device or helper that no longer exists; see <see cref="AutomationResponse.MissingReferences"/>.</summary>
    public int MissingReferenceCount { get; init; }

    /// <summary>Input parameters among <see cref="MissingReferenceCount"/>.</summary>
    public int MissingInputCount { get; init; }

    /// <summary>Workflow blocks among <see cref="MissingReferenceCount"/>.</summary>
    public int MissingBlockCount { get; init; }
}

public sealed record CreateAutomationRequest(
    [StringLength(200)] [NoControlCharacters] string Name,
    [StringLength(2000)] [NoControlCharacters(AllowLineBreaks = true)] string? Description,
    Guid WorkflowId,
    [UnboundedText("free-form JSON payload")] string? InputParametersJson,
    IReadOnlyCollection<CreateAutomationTriggerRequest>? Triggers,
    Guid? FolderId = null,
    [StringLength(16)] [NoControlCharacters] string? TriggerMatchMode = null);

/// <summary>A non-null <paramref name="Id"/> replaces an existing trigger IN PLACE, preserving the identity the
/// public webhook URL and invocation history are keyed by. A null id creates a new trigger.</summary>
public sealed record UpdateAutomationTriggerItem(
    Guid? Id,
    [StringLength(256)] [NoControlCharacters] string TriggerTypeId,
    [UnboundedText("free-form JSON payload")] string ConfigurationJson);

public sealed record UpdateAutomationRequest(
    [StringLength(200)] [NoControlCharacters] string Name,
    [StringLength(2000)] [NoControlCharacters(AllowLineBreaks = true)] string? Description,
    Guid WorkflowId,
    [UnboundedText("free-form JSON payload")] string? InputParametersJson,
    Guid? FolderId = null,
    IReadOnlyCollection<UpdateAutomationTriggerItem>? Triggers = null,
    [StringLength(16)] [NoControlCharacters] string? TriggerMatchMode = null);

public sealed record AutomationFolderResponse(
    Guid Id,
    string Name,
    string? Icon,
    string? Color,
    Guid CreatedByUserId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record CreateAutomationFolderRequest(
    [Required][StringLength(200)][NoControlCharacters] string Name,
    [StringLength(64)][NoControlCharacters] string? Icon,
    [StringLength(64)][NoControlCharacters] string? Color);

public sealed record UpdateAutomationFolderRequest(
    [Required][StringLength(200)][NoControlCharacters] string Name,
    [StringLength(64)][NoControlCharacters] string? Icon,
    [StringLength(64)][NoControlCharacters] string? Color);

/// <param name="HasMissingDeviceReference">The trigger's device or helper no longer exists, so it can never fire. Computed on read, NOT
/// stored: the reference rots on the device side, so save-time validation cannot catch it.</param>
public sealed record AutomationTriggerResponse(
    Guid Id,
    string TriggerTypeId,
    string TriggerDisplayName,
    string ConfigurationJson,
    bool IsEnabled,
    DateTimeOffset CreatedAtUtc,
    bool HasMissingDeviceReference = false);

public sealed record CreateAutomationTriggerRequest(
    [StringLength(256)] [NoControlCharacters] string TriggerTypeId,
    [UnboundedText("free-form JSON payload")] string ConfigurationJson);

public sealed record UpdateAutomationTriggerRequest(
    [StringLength(256)] [NoControlCharacters] string TriggerTypeId,
    [UnboundedText("free-form JSON payload")] string ConfigurationJson);

public sealed record SetEnabledRequest(bool IsEnabled);

/// <summary>Whether one workflow may start. The workflow library's responses carry no such flag, so Reeve answers it itself.</summary>
public sealed record WorkflowEnabledResponse(Guid WorkflowId, bool IsEnabled);

/// <summary>The workflows of the caller that are switched off; every other one of theirs may start.</summary>
public sealed record WorkflowEnabledStatesResponse(IReadOnlyCollection<Guid> DisabledWorkflowIds);

/// <summary>The workflows of the caller that hold the C# script block: those whose published version holds it, which
/// cannot start while scripting is off, and those whose unpublished draft holds it, which cannot be saved or published.</summary>
public sealed record WorkflowScriptHoldersResponse(IReadOnlyCollection<Guid> PublishedHolderIds, IReadOnlyCollection<Guid> DraftHolderIds);

public sealed record SetDebugModeRequest(bool IsDebugMode);

public sealed record TriggerTypeResponse(
    string TriggerTypeId,
    string DisplayName,
    string Description,
    IReadOnlyCollection<PluginConfigFieldResponse> ConfigurationSchema);

/// <summary>What a write did with the workflow text it was given, the same values on every door that saves one. Only
/// <see cref="DraftDoesNotCompile"/> carries diagnostics, and only it and <see cref="DraftCompiles"/> say a verdict was reached.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkflowSaveOutcome>))]
public enum WorkflowSaveOutcome
{
    /// <summary>No text was written and no draft stands: the current version is the text sent. Nothing to publish.</summary>
    Unchanged,

    /// <summary>No text was written; the draft that stands was not compiled by this write.</summary>
    DraftUnchanged,

    /// <summary>The written version is the current one.</summary>
    Published,

    /// <summary>The written version is the draft and does not compile; the diagnostics say why.</summary>
    DraftDoesNotCompile,

    /// <summary>The written version is the draft, nobody asked to publish it, and it compiles.</summary>
    DraftCompiles,

    /// <summary>The written version is the draft, nobody asked to publish it, and this write reached no verdict on it:
    /// compiling it faulted, another write changed it first, or it was written inside a transaction the host commits.</summary>
    DraftNotJudged,

    /// <summary>The written version is the draft, a publish was asked, and it is still owed: the host commits first, or
    /// compiling or promoting it faulted. Nothing is known to be wrong with it; publish the draft later.</summary>
    PublishDeferred,
}

/// <summary>The members every door that saves a workflow text answers with; <see cref="WorkflowSaveOutcome"/> says
/// which of them mean something. VersionId is null exactly when no text was written.</summary>
public interface IWorkflowSaveAnswer
{
    WorkflowSaveOutcome Outcome { get; }
    Guid? VersionId { get; }
    int? VersionNumber { get; }
    IReadOnlyList<CompilationDiagnosticResponse> Diagnostics { get; }
    bool VersionPublished { get; }
    bool PublishDeferred { get; }
}

/// <summary>What an update did. Cascade is null unless the update published: only a publish changes what the
/// automations run.</summary>
public sealed record UpdateWorkflowResponse(
    WorkflowResponse Workflow,
    CascadeValidationResult? Cascade,
    WorkflowSaveOutcome Outcome,
    Guid? VersionId,
    int? VersionNumber,
    IReadOnlyList<CompilationDiagnosticResponse> Diagnostics) : IWorkflowSaveAnswer
{
    public bool VersionPublished => Outcome == WorkflowSaveOutcome.Published;
    public bool PublishDeferred => Outcome == WorkflowSaveOutcome.PublishDeferred;
}

/// <summary>What a create or an import did. Both ask to publish, so the outcome is Published, DraftDoesNotCompile, or
/// PublishDeferred inside a transaction the caller commits, which then publishes the draft.</summary>
public sealed record CreateWorkflowResponse(
    WorkflowResponse Workflow,
    WorkflowSaveOutcome Outcome,
    Guid? VersionId,
    int? VersionNumber,
    IReadOnlyList<CompilationDiagnosticResponse> Diagnostics) : IWorkflowSaveAnswer
{
    /// <summary>The secret entries an import left out of the stored version; empty for a create.</summary>
    public IReadOnlyList<DroppedWorkflowSecretResponse> DroppedSecrets { get; init; } = [];

    public bool VersionPublished => Outcome == WorkflowSaveOutcome.Published;
    public bool PublishDeferred => Outcome == WorkflowSaveOutcome.PublishDeferred;
}

/// <summary>A secret entry an import left out instead of storing; the site and the reason, never the value. <c>CanvasPath</c> is opaque (empty at the root);
/// <c>Reason</c> is <c>masked</c>, <c>foreign-protected</c>, <c>codec-missing</c>, or <c>protect-refused: …</c> / <c>reference-refused: …</c>.</summary>
public sealed record DroppedWorkflowSecretResponse(string CanvasPath, string NodeId, string Input, string Key, string? EdgeId, string Reason)
{
    public static IReadOnlyList<DroppedWorkflowSecretResponse> From(IEnumerable<ReeveWorkflow.Abstractions.WorkflowDroppedSecret> dropped) =>
        [.. dropped.Select(d => new DroppedWorkflowSecretResponse(d.CanvasPath, d.NodeId, d.Input, d.Key, d.EdgeId, d.Reason))];
}

/// <summary>One reason a workflow version does not compile. CanvasPath is empty on the root canvas and names each
/// sub-canvas below it as the node that owns it and the branch that names it there.</summary>
public sealed record CompilationDiagnosticResponse(
    string RuleId,
    string Message,
    string? NodeId,
    string? PortName,
    IReadOnlyList<CanvasPathSegmentResponse> CanvasPath,
    string? BlockSource);

public sealed record CanvasPathSegmentResponse(string NodeId, string BranchName);

public sealed record CascadeValidationResult(
    bool HasErrors,
    IReadOnlyCollection<DisabledAutomationInfo> DisabledAutomations);

public sealed record DisabledAutomationInfo(
    Guid AutomationId,
    string AutomationName,
    string Reason);

public sealed record WorkflowImportRequest(
    WorkflowExportDto Definition,
    [StringLength(200)] [NoControlCharacters] string? OverrideName,
    Guid? FolderId,
    IReadOnlyDictionary<string, string>? DeviceIdMapping,
    IReadOnlyDictionary<string, string>? RoomIdMapping);

public sealed record SceneExportDto(
    string SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    string Name,
    string? Description,
    string? Icon,
    string? Color,
    bool IsEnabled,
    IReadOnlyCollection<SceneExportDeviceActionDto> Actions);

public sealed record SceneExportDeviceActionDto(
    Guid DeviceId,
    string CapabilityKey,
    string TargetValueJson);

/// <param name="SourceId">The id the exported workflow had on its source host, so workflows of one bundle that call each
/// other by it can be pointed at their copies on import. Absent for a scene and for a bundle exported before it was written.</param>
public sealed record BundleManifestItem(
    string Slug,
    string Name,
    string? Description,
    Guid? SourceId = null);

public sealed record BundleManifest(
    string SchemaVersion,
    string Name,
    string? Description,
    string? Author,
    string? License,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyCollection<string> RequiredPluginIds,
    IReadOnlyCollection<BundleManifestItem> Workflows,
    IReadOnlyCollection<BundleManifestItem> Scenes);

public sealed record BundleExportDto(
    BundleManifest Manifest,
    IReadOnlyDictionary<string, WorkflowExportDto> Workflows,
    IReadOnlyDictionary<string, SceneExportDto> Scenes);

/// <summary>What an import would need before it runs, in Reeve's words. The library groups references by
/// port type; devices and rooms are named here, where they belong.</summary>
public sealed record WorkflowImportValidationResult(
    IReadOnlyCollection<string> MissingBlockTypeIds,
    IReadOnlyCollection<string> DeviceReferenceIds,
    IReadOnlyCollection<string> RoomReferenceIds,
    IReadOnlyCollection<string> MissingWorkflowIds)
{
    /// <summary>Reads the library's answer into Reeve's: devices from <c>Device</c> and each subtype atom, rooms from <c>Room</c>,
    /// each nullable or not. A collection port files under its element type, so one shipment and many read alike.</summary>
    public static WorkflowImportValidationResult From(
        ReeveWorkflow.Abstractions.WorkflowImportValidationResult library) =>
        new(library.MissingBlockTypeIds,
            Group(library, IsDeviceGroup),
            Group(library, name => name == "Room"),
            library.MissingWorkflowIds);

    private static string[] Group(ReeveWorkflow.Abstractions.WorkflowImportValidationResult library, Func<string, bool> names) =>
        [.. library.ReferenceIdsByPortType
            .Where(group => names(group.Key.EndsWith('?') ? group.Key[..^1] : group.Key))
            .SelectMany(group => group.Value)
            .Distinct(StringComparer.Ordinal)];

    private static bool IsDeviceGroup(string name) =>
        name == "Device"
        || (name.EndsWith("Device", StringComparison.Ordinal) && name[..^"Device".Length] is { Length: > 0 } member
            && member.All(char.IsLetter)
            && Enum.TryParse<Devices.Canonical.DeviceType>(member, ignoreCase: false, out var type)
            && type != Devices.Canonical.DeviceType.Unknown);
}

public sealed record BundleImportValidationResult(
    IReadOnlyCollection<string> MissingBlockTypeIds,
    IReadOnlyCollection<string> MissingSceneIds,
    IReadOnlyDictionary<string, WorkflowImportValidationResult> WorkflowValidations,
    IReadOnlyCollection<string> DeviceReferenceIds,
    IReadOnlyCollection<string> RoomReferenceIds);

public sealed record BundleImportRequest(
    BundleManifest Manifest,
    IReadOnlyDictionary<string, WorkflowExportDto> Workflows,
    IReadOnlyDictionary<string, SceneExportDto> Scenes,
    IReadOnlyDictionary<string, string>? DeviceIdMapping,
    IReadOnlyDictionary<string, string>? RoomIdMapping,
    IReadOnlyDictionary<string, string>? WorkflowNameOverrides,
    IReadOnlyDictionary<string, string>? SceneNameOverrides,
    Guid? FolderId);

/// <summary>What a bundle import created, and for each workflow whether it published once the import committed.</summary>
public sealed record BundleBulkImportResult(
    IReadOnlyCollection<Guid> WorkflowIds,
    IReadOnlyCollection<Guid> SceneIds,
    IReadOnlyList<ImportedWorkflowPublication> Workflows);

/// <summary>What publishing a workflow an import created did, once the import committed: Published, DraftDoesNotCompile,
/// PublishDeferred when the publish faulted, or Unchanged when it had no draft to publish.</summary>
public sealed record ImportedWorkflowPublication(
    Guid WorkflowId,
    WorkflowSaveOutcome Outcome,
    Guid? VersionId,
    int? VersionNumber,
    IReadOnlyList<CompilationDiagnosticResponse> Diagnostics) : IWorkflowSaveAnswer
{
    public bool VersionPublished => Outcome == WorkflowSaveOutcome.Published;
    public bool PublishDeferred => Outcome == WorkflowSaveOutcome.PublishDeferred;

    /// <summary>The imported workflow's name; a bundle import sets it on every entry.</summary>
    public string? WorkflowName { get; init; }

    /// <summary>The secret entries the import left out of this workflow.</summary>
    public IReadOnlyList<DroppedWorkflowSecretResponse> DroppedSecrets { get; init; } = [];
}

public sealed record BundleImportFormRequest(
    IReadOnlyDictionary<string, string>? DeviceIdMapping,
    IReadOnlyDictionary<string, string>? RoomIdMapping,
    IReadOnlyDictionary<string, string>? WorkflowNameOverrides,
    IReadOnlyDictionary<string, string>? SceneNameOverrides,
    Guid? FolderId);

public sealed record WebhookResponse(
    string Id,
    string Label,
    string FullUrl,
    DateTimeOffset? LastInvokedAt,
    int TotalInvocations);

public sealed record WebhookInvocationResponse(
    Guid Id,
    DateTimeOffset Timestamp,
    string? SourceIp,
    int StatusCode,
    string? HeadersJson,
    string? BodyJson);

public sealed record ReplayWebhookRequest(
    Guid InvocationId);
