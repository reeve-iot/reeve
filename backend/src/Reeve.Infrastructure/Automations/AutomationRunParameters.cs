namespace Reeve.Infrastructure.Automations;

public sealed record AutomationRunParameters(Guid WorkflowId, string? InputParametersJson, bool IsDebugMode)
;
