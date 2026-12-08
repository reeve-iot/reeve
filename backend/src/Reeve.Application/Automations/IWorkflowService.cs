using Reeve.Contracts;
using ReeveWorkflow.Abstractions;
using WorkflowImportValidationResult = Reeve.Contracts.WorkflowImportValidationResult;

namespace Reeve.Application.Automations;

public interface IWorkflowService
{
    Task<IReadOnlyCollection<WorkflowSummaryResponse>> GetWorkflowsAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<WorkflowResponse> GetWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default);

    Task<CreateWorkflowResponse> CreateWorkflowAsync(Guid userId, CreateWorkflowRequest request, CancellationToken cancellationToken = default);

    Task<UpdateWorkflowResponse> UpdateWorkflowAsync(Guid userId, Guid workflowId, UpdateWorkflowRequest request, CancellationToken cancellationToken = default);

    Task DeleteWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<WorkflowBlockTypeResponse>> GetBlockTypesAsync(CancellationToken cancellationToken = default);

    Task<WorkflowScriptingMetadataResponse> GetScriptingMetadataAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<TriggerTypeResponse>> GetTriggerTypesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<ExpressionContextSchemaNode>> GetTriggerPayloadSchemaAsync(
        Guid userId, Guid workflowId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyCollection<ExpressionContextSchemaNode>>([]);

    Task<IReadOnlyCollection<WorkflowExecutionResponse>> GetExecutionsAsync(Guid userId, Guid workflowId, bool? hasErrors = null, string? status = null, CancellationToken cancellationToken = default);

    Task<PagedWorkflowExecutionsResponse> GetExecutionsPagedAsync(Guid userId, Guid workflowId, int skip = 0, int take = 50, bool? hasErrors = null, string? status = null, CancellationToken cancellationToken = default);

    Task<WorkflowExecutionDetailResponse> GetExecutionAsync(Guid userId, Guid workflowId, Guid executionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<WorkflowExecutionStepResponse>> GetExecutionReplayAsync(Guid userId, Guid workflowId, Guid executionId, CancellationToken cancellationToken = default);

    Task<WorkflowExportDto> ExportWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default);

    Task<WorkflowImportValidationResult> ValidateWorkflowImportAsync(
        string? definitionJson, string? inputParametersJson, string? outputParametersJson, CancellationToken cancellationToken = default);

    Task<CreateWorkflowResponse> ImportWorkflowAsync(Guid userId, WorkflowImportRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<WorkflowVersionSummaryResponse>> GetWorkflowVersionsAsync(Guid userId, Guid workflowId, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default);

    Task<WorkflowVersionResponse> GetWorkflowVersionAsync(Guid userId, Guid workflowId, int versionNumber, CancellationToken cancellationToken = default);

    Task<WorkflowResponse> PublishWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken = default);

    Task<WorkflowResponse> RollbackWorkflowAsync(Guid userId, Guid workflowId, int versionNumber, CancellationToken cancellationToken = default);

    Task<WorkflowDiffResponse> DiffVersionsAsync(Guid userId, Guid workflowId, int versionA, int versionB, CancellationToken cancellationToken = default);
}
