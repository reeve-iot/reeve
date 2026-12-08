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
