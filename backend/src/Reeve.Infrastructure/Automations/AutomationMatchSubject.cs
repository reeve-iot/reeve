using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Automations;

internal sealed record AutomationMatchSubject(
    bool AutomationEnabled,
    Guid WorkflowId,
    string? InputParametersJson,
    bool IsDebugMode,
    AutomationTriggerMatchMode MatchMode,
    Guid OwnerUserId,
    List<AutomationTriggerRow> Triggers)
{
    public AutomationRunParameters RunParameters => new(WorkflowId, InputParametersJson, IsDebugMode);
}

internal sealed record AutomationTriggerRow(Guid Id, bool IsEnabled, string TriggerTypeId, string ConfigurationJson)
{
    public ArmedTriggerIdentity Identity => new(TriggerTypeId, ConfigurationJson);
}
