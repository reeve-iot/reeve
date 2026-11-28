using Reeve.Contracts;

using ReeveWorkflow.Abstractions;
namespace Reeve.Application.Automations;

public interface IAutomationService
{
    Task<IReadOnlyCollection<AutomationSummaryResponse>> GetAutomationsAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<AutomationResponse> GetAutomationAsync(Guid userId, Guid automationId, CancellationToken cancellationToken = default);

    Task<AutomationResponse> CreateAutomationAsync(Guid userId, CreateAutomationRequest request, CancellationToken cancellationToken = default);

    Task<AutomationResponse> UpdateAutomationAsync(Guid userId, Guid automationId, UpdateAutomationRequest request, CancellationToken cancellationToken = default);

    Task DeleteAutomationAsync(Guid userId, Guid automationId, CancellationToken cancellationToken = default);

    Task<AutomationResponse> SetEnabledAsync(Guid userId, Guid automationId, bool isEnabled, CancellationToken cancellationToken = default);

    Task<AutomationResponse> SetDebugModeAsync(Guid userId, Guid automationId, bool isDebugMode, CancellationToken cancellationToken = default);

    Task<AutomationTriggerResponse> AddTriggerAsync(Guid userId, Guid automationId, CreateAutomationTriggerRequest request, CancellationToken cancellationToken = default);

    Task<AutomationTriggerResponse> UpdateTriggerAsync(Guid userId, Guid automationId, Guid triggerId, UpdateAutomationTriggerRequest request, CancellationToken cancellationToken = default);

    Task DeleteTriggerAsync(Guid userId, Guid automationId, Guid triggerId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<WorkflowExecutionResponse>> GetExecutionsAsync(Guid userId, Guid automationId, bool? hasErrors = null, string? status = null, CancellationToken cancellationToken = default);

    Task<PagedWorkflowExecutionsResponse> GetExecutionsPagedAsync(Guid userId, Guid automationId, int skip = 0, int take = 50, bool? hasErrors = null, string? status = null, CancellationToken cancellationToken = default);

    Task<WorkflowExecutionDetailResponse> GetExecutionAsync(Guid userId, Guid automationId, Guid executionId, CancellationToken cancellationToken = default);
}
