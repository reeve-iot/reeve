using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Reeve.Contracts.Validation;
using ReeveWorkflow.Abstractions;

namespace Reeve.Contracts;

/// <summary>Body of a debugger execute: the input parameters the run starts with, a JSON object keyed by parameter name.</summary>
public sealed record ExecuteDebugSessionRequest(
    [UnboundedText("free-form JSON payload")] string? InputParametersJson);

public static class AutomationHoldReasons
{
    public const string DeviceModel = "device model";
    public const string WorkflowInputsChanged = "workflow inputs changed";
    public const string DeviceRemoved = "device removed";
}

/// <summary>One reason the system stops an automation.</summary>
public sealed record AutomationHoldResponse(string Reason, string? Detail, DateTimeOffset PlacedAtUtc);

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

    /// <summary>The person's own switch. <see cref="IsEnabled"/> says whether the automation runs now.</summary>
    public bool IsSwitchedOn { get; init; }

    /// <summary>What the system holds this automation for. An automation with a hold does not run.</summary>
    public IReadOnlyList<AutomationHoldResponse> Holds { get; init; } = [];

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

    /// <summary>The person's own switch. <see cref="IsEnabled"/> says whether the automation runs now.</summary>
    public bool IsSwitchedOn { get; init; }

    /// <summary>What the system holds this automation for. An automation with a hold does not run.</summary>
    public IReadOnlyList<AutomationHoldResponse> Holds { get; init; } = [];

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
