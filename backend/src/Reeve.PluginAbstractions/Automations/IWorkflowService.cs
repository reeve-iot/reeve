using Reeve.Contracts;
using ReeveWorkflow.Abstractions;
using WorkflowImportValidationResult = Reeve.Contracts.WorkflowImportValidationResult;

namespace Reeve.PluginAbstractions.Automations;

public interface IWorkflowService
{
    Task<IReadOnlyCollection<WorkflowSummaryResponse>> GetWorkflowsAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<WorkflowResponse> GetWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default);

    Task<CreateWorkflowResponse> CreateWorkflowAsync(Guid userId, CreateWorkflowRequest request, CancellationToken cancellationToken = default);

    Task<UpdateWorkflowResponse> UpdateWorkflowAsync(Guid userId, Guid workflowId, UpdateWorkflowRequest request, CancellationToken cancellationToken = default);

    Task DeleteWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<WorkflowBlockTypeResponse>> GetBlockTypesAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the "cheatsheet" of everything a C# Script block author can use: globals, auto-imported
    /// namespaces, referenced assemblies, and the full <c>Host</c> facade member surface. Process-stable; built on each call.</summary>
    Task<WorkflowScriptingMetadataResponse> GetScriptingMetadataAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<TriggerTypeResponse>> GetTriggerTypesAsync(CancellationToken cancellationToken = default);

    /// <summary>The fire-envelope leaves offered under <c>${trigger.*}</c> for one workflow — empty for a workflow the
    /// caller does not own or one bound to nothing, and defaulted so an implementation predating it still loads.</summary>
    Task<IReadOnlyCollection<ExpressionContextSchemaNode>> GetTriggerPayloadSchemaAsync(
        Guid userId, Guid workflowId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyCollection<ExpressionContextSchemaNode>>([]);

    Task<IReadOnlyCollection<WorkflowExecutionResponse>> GetExecutionsAsync(Guid userId, Guid workflowId, bool? hasErrors = null, string? status = null, CancellationToken cancellationToken = default);

    /// <summary>Paginated overload. Default page size 50; max 200.</summary>
    Task<PagedWorkflowExecutionsResponse> GetExecutionsPagedAsync(Guid userId, Guid workflowId, int skip = 0, int take = 50, bool? hasErrors = null, string? status = null, CancellationToken cancellationToken = default);

    Task<WorkflowExecutionDetailResponse> GetExecutionAsync(Guid userId, Guid workflowId, Guid executionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<WorkflowExecutionStepResponse>> GetExecutionReplayAsync(Guid userId, Guid workflowId, Guid executionId, CancellationToken cancellationToken = default);

    Task<WorkflowExportDto> ExportWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default);

    /// <summary>Runs an import's whole order with no mapping and stores nothing: what the import would refuse is thrown, what it
    /// would need is answered. The parameter lists are the ones the import will store (null is none).</summary>
    Task<WorkflowImportValidationResult> ValidateWorkflowImportAsync(
        string? definitionJson, string? inputParametersJson, string? outputParametersJson, CancellationToken cancellationToken = default);

    Task<CreateWorkflowResponse> ImportWorkflowAsync(Guid userId, WorkflowImportRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<WorkflowVersionSummaryResponse>> GetWorkflowVersionsAsync(Guid userId, Guid workflowId, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default);

    Task<WorkflowVersionResponse> GetWorkflowVersionAsync(Guid userId, Guid workflowId, int versionNumber, CancellationToken cancellationToken = default);

    Task<WorkflowResponse> PublishWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default);

    Task<WorkflowResponse> RollbackWorkflowAsync(Guid userId, Guid workflowId, int versionNumber, CancellationToken cancellationToken = default);

    Task<WorkflowDiffResponse> DiffVersionsAsync(Guid userId, Guid workflowId, int versionA, int versionB, CancellationToken cancellationToken = default);
}
