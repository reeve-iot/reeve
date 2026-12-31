namespace Reeve.Application.Blueprints;

public sealed class BlueprintRepositoryNotFoundException(Guid repoId)
    : Exception($"Blueprint repository {repoId} was not found.");

public sealed class BlueprintNotFoundException(string blueprintId)
    : Exception($"Blueprint '{blueprintId}' was not found.");

public sealed class BlueprintTamperedOrUnavailableException(string blueprintId)
    : Exception($"Blueprint '{blueprintId}' is tampered or unavailable.");

public sealed class BlueprintContentMemberUnknownException(string blueprintId, string member)
    : Exception($"Blueprint '{blueprintId}': the content has a member '{member}' that neither a blueprint nor a workflow export has.")
{
    public string BlueprintId { get; } = blueprintId;
    public string Member { get; } = member;
}

public sealed class BlueprintCSharpScriptApprovalRequiredException(IReadOnlyCollection<string> scriptNodeIds)
    : Exception($"Blueprint contains CSharpScript nodes that require explicit approval: {string.Join(", ", scriptNodeIds)}.")
{
    public const string ErrorCode = "script_approval_required";

    public IReadOnlyCollection<string> ScriptNodeIds { get; } = scriptNodeIds;
}

public sealed class BlueprintWorkflowDraftWouldBeDiscardedException(Guid workflowId)
    : Exception($"Workflow {workflowId} has unpublished draft changes that the blueprint re-render would discard. Confirm the discard to continue.")
{
    public const string ErrorCode = "draft_discard_required";

    public Guid WorkflowId { get; } = workflowId;
}

public sealed class InvalidBlueprintManifestException(string reason)
    : Exception($"Invalid blueprint manifest: {reason}.");

public sealed class InvalidBlueprintRepositoryUrlException(string url, string? reason = null, string? detail = null)
    : Exception(detail is null
        ? $"The URL '{url}' is not allowed. Use github.com, gitlab.com, or provide an absolute RawUrlTemplate containing both '{{branch}}' and '{{path}}' placeholders."
        : $"The URL '{url}' is not allowed. {detail}")
{
    public string? Reason { get; } = reason;
}

public sealed class BlueprintInstallationNotFoundException(Guid installationId)
    : Exception($"Blueprint installation '{installationId}' was not found.")
{
    public Guid InstallationId { get; } = installationId;
}

public sealed class InvalidBlueprintInputSchemaException(string blueprintId, string field, string reason)
    : Exception($"Blueprint '{blueprintId}': input schema error at '{field}': {reason}.")
{
    public string BlueprintId { get; } = blueprintId;
    public string Field { get; } = field;
    public string Reason { get; } = reason;
}

public sealed class BlueprintInputBindingValidationException(
    string blueprintId,
    IReadOnlyList<BindingValidationError> errors)
    : Exception($"Blueprint '{blueprintId}': {errors.Count} input binding(s) failed validation: {string.Join("; ", errors.Select(e => $"{e.InputName}: {e.ErrorCode}"))}.")
{
    public string BlueprintId { get; } = blueprintId;
    public IReadOnlyList<BindingValidationError> Errors { get; } = errors;
}

public sealed class BlueprintUpdateRequiresNewBindingsException(
    string blueprintId,
    IReadOnlyList<string> missingInputNames)
    : Exception($"Blueprint '{blueprintId}': update requires new bindings for: {string.Join(", ", missingInputNames)}.")
{
    public string BlueprintId { get; } = blueprintId;
    public IReadOnlyList<string> MissingInputNames { get; } = missingInputNames;
}

public sealed record BindingValidationError(string InputName, string ErrorCode, string? Detail = null);

public sealed class BlueprintRollbackInstallationRequiredException(string blueprintId, int installations)
    : Exception($"Blueprint '{blueprintId}' is installed {installations} times. Name the installation to roll back with installationId.");

public sealed class BlueprintRollbackVersionNotFoundException(string blueprintId, string version)
    : Exception($"No prior install found for blueprint '{blueprintId}' version '{version}'.");

public sealed class BlueprintRollbackRequiresNewBindingsException(
    string blueprintId,
    string version,
    IReadOnlyList<string> missingInputNames)
    : Exception($"Blueprint '{blueprintId}' version '{version}' needs input values this installation does not have: {string.Join(", ", missingInputNames)}. Nothing was changed. To provide them, uninstall the blueprint and install it again.")
{
    public IReadOnlyList<string> MissingInputNames { get; } = missingInputNames;
}

public sealed class BlueprintRollbackWorkflowMissingException(Guid workflowId)
    : Exception($"Workflow {workflowId} of this installation no longer exists. Uninstall the blueprint and install it again.");
