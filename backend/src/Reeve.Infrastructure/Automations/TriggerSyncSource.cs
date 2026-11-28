namespace Reeve.Infrastructure.Automations;

public interface ITriggerSyncSource
{
    Task<TriggerSyncInput?> TryReadAsync(CancellationToken cancellationToken);

    Task WaitUntilServingAsync(TimeSpan bound, CancellationToken cancellationToken);
}

public sealed record TriggerSyncInput(IReadOnlyList<TriggerSyncRow> EnabledTriggers, Func<Guid, bool> DeviceExists);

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
