using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Reeve.Infrastructure.Automations.Reconciling;

public sealed class AutomationState
{
    private AutomationState(
        FrozenDictionary<Guid, AutomationRecord> automations, ImmutableArray<TriggerSyncRow> enabledTriggers)
    {
        Automations = automations;
        EnabledTriggers = enabledTriggers;
    }

    internal FrozenDictionary<Guid, AutomationRecord> Automations { get; }

    internal ImmutableArray<TriggerSyncRow> EnabledTriggers { get; }

    internal static AutomationState Build(IReadOnlyList<AutomationRow> automations, IReadOnlyList<TriggerRow> triggers)
    {
        var byAutomation = triggers.ToLookup(trigger => trigger.AutomationId);
        var records = automations.ToFrozenDictionary(
            row => row.Id, row => new AutomationRecord(row, [.. byAutomation[row.Id]]));
        var enabled = records.Values
            .Where(record => record.Row.IsEnabled)
            .SelectMany(record => record.Triggers
                .Where(trigger => trigger.IsEnabled)
                .Select(trigger => new TriggerSyncRow(
                    trigger.Id, trigger.AutomationId, trigger.TriggerTypeId, trigger.ConfigurationJson,
                    record.Row.WorkflowId, record.Row.InputParametersJson, record.Row.IsDebugMode,
                    record.Row.CreatedByUserId)))
            .ToImmutableArray();
        return new AutomationState(records, enabled);
    }
}

internal sealed record AutomationRecord(AutomationRow Row, ImmutableArray<TriggerRow> Triggers);

internal sealed record AutomationRow(
    Guid Id, bool IsEnabled, Guid WorkflowId, string? InputParametersJson, bool IsDebugMode, Guid CreatedByUserId);

internal sealed record TriggerRow(
    Guid Id, Guid AutomationId, string TriggerTypeId, string ConfigurationJson, bool IsEnabled);
