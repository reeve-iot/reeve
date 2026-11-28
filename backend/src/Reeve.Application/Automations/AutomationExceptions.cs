using ReeveWorkflow.Core.Compilation;

namespace Reeve.Application.Automations;

public sealed class AutomationNotFoundException(Guid automationId) : Exception($"Automation '{automationId}' was not found.")
{
    public Guid AutomationId { get; } = automationId;
}

public sealed class AutomationFolderNotFoundException(Guid folderId) : Exception($"Automation folder '{folderId}' was not found.")
{
    public Guid FolderId { get; } = folderId;
}

public sealed class AutomationTriggerNotFoundException(Guid triggerId) : Exception($"Trigger '{triggerId}' was not found.")
{
    public Guid TriggerId { get; } = triggerId;
}

public sealed class WorkflowInUseException(Guid workflowId) : Exception($"Workflow '{workflowId}' is used by automations and cannot be deleted.")
{
    public Guid WorkflowId { get; } = workflowId;
}

public sealed class WorkflowHasBlueprintInstallationException(Guid workflowId, int installationCount)
    : Exception($"Workflow '{workflowId}' was installed from a blueprint and cannot be deleted while {installationCount} blueprint provenance record(s) exist. Uninstall the blueprint installation(s) first.")
{
    public Guid WorkflowId { get; } = workflowId;
    public int InstallationCount { get; } = installationCount;
}

public sealed class WorkflowHasActiveExecutionsException(Guid workflowId, int count)
    : Exception($"Workflow '{workflowId}' has {count} active execution(s) and cannot be deleted. Cancel or wait for in-flight executions to finish first.")
{
    public Guid WorkflowId { get; } = workflowId;
    public int ActiveExecutionCount { get; } = count;
}

public sealed class InvalidTriggerTypeException(string triggerTypeId) : Exception($"Trigger type '{triggerTypeId}' is not available.")
{
    public string TriggerTypeId { get; } = triggerTypeId;
}

public sealed class WorkflowImportMissingBlockTypesException(IReadOnlyCollection<string> missingBlockTypeIds)
    : Exception($"Cannot import workflow: missing block types: {string.Join(", ", missingBlockTypeIds)}")
{
    public IReadOnlyCollection<string> MissingBlockTypeIds { get; } = missingBlockTypeIds.ToArray();
}

public sealed class WorkflowImportMissingWorkflowsException(IReadOnlyCollection<string> missingWorkflowIds)
    : Exception($"Cannot import workflow: it calls workflows this host does not have: {string.Join(", ", missingWorkflowIds)}")
{
    public IReadOnlyCollection<string> MissingWorkflowIds { get; } = missingWorkflowIds.ToArray();
}

public sealed class BundleWorkflowRefusedException(string slug, Exception refusal)
    : Exception($"Workflow '{slug}' of the bundle is refused: {refusal.Message}", refusal)
{
    public string Slug { get; } = slug;

    public IReadOnlyList<CompilationDiagnostic> Diagnostics { get; } =
        refusal is WorkflowDoesNotCompileException refused ? refused.Diagnostics : [];
}

public sealed class WorkflowSaveRefusedException(string message, string code) : Exception(message)
{
    public string Code { get; } = code;
}

public static class WorkflowFolderRefusalCodes
{
    public const string KeyRefused = "host-metadata-key-refused";

    public const string FolderMalformed = "host-metadata-folder-malformed";

    public const string FolderNotFound = "host-metadata-folder-not-found";
}

public sealed class AutomationBlockedByDeviceModelException(Guid automationId) : Exception($"Automation '{automationId}' has unresolved device model errors.")
{
    public Guid AutomationId { get; } = automationId;
}

public sealed class AutomationInputBindingRefusedException(string parameter, string code, string reason)
    : Exception($"Input '{parameter}': {reason}")
{
    public string Parameter { get; } = parameter;

    public string Code { get; } = code;
}
