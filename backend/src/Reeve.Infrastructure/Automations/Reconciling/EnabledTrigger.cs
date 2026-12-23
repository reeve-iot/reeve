namespace Reeve.Infrastructure.Automations.Reconciling;

public sealed record EnabledTrigger(
    Guid Id,
    Guid AutomationId,
    string TriggerTypeId,
    string ConfigurationJson,
    Guid CreatedByUserId);
