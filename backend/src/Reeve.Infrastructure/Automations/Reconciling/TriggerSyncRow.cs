namespace Reeve.Infrastructure.Automations.Reconciling;

public sealed record TriggerSyncRow(
    Guid Id,
    Guid AutomationId,
    string TriggerTypeId,
    string ConfigurationJson,
    Guid WorkflowId,
    string? InputParametersJson,
    bool IsDebugMode,
    Guid CreatedByUserId)
{
    public AutomationRunParameters RunParameters => new(WorkflowId, InputParametersJson, IsDebugMode);
}
