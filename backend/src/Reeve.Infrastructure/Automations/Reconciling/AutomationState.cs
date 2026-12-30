using System.Collections.Frozen;
using System.Collections.Immutable;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Automations.Reconciling;

public sealed class AutomationState
{
    private AutomationState(
        FrozenDictionary<Guid, AutomationRecord> automations,
        ImmutableArray<EnabledTrigger> enabledTriggers,
        FrozenDictionary<Guid, Guid> triggerOwners)
    {
        TriggerOwners = triggerOwners;
        Automations = automations;
        EnabledTriggers = enabledTriggers;
    }

    internal FrozenDictionary<Guid, AutomationRecord> Automations { get; }

    internal ImmutableArray<EnabledTrigger> EnabledTriggers { get; }

    internal FrozenDictionary<Guid, Guid> TriggerOwners { get; }

    internal static AutomationState Build(IReadOnlyList<AutomationRow> automations, IReadOnlyList<TriggerRow> triggers)
    {
        var byAutomation = triggers.ToLookup(trigger => trigger.AutomationId);
        var records = automations.ToFrozenDictionary(
            row => row.Id, row => new AutomationRecord(row, [.. byAutomation[row.Id]]));
        var enabled = records.Values
            .Where(record => record.Row.IsEnabled)
            .SelectMany(record => record.Triggers
                .Where(trigger => trigger.IsEnabled)
                .Select(trigger => new EnabledTrigger(
                    trigger.Id, trigger.AutomationId, trigger.TriggerTypeId, trigger.ConfigurationJson,
                    record.Row.CreatedByUserId)))
            .ToImmutableArray();
        var owners = records.Values
            .SelectMany(record => record.Triggers.Select(trigger => (trigger.Id, Owner: record.Row.CreatedByUserId)))
            .ToFrozenDictionary(pair => pair.Id, pair => pair.Owner);
        return new AutomationState(records, enabled, owners);
    }
}

internal sealed record AutomationRecord(AutomationRow Row, ImmutableArray<TriggerRow> Triggers);

internal sealed record AutomationRow(
    Guid Id,
    string Name,
    bool IsEnabled,
    Guid WorkflowId,
    string? InputParametersJson,
    bool IsDebugMode,
    Guid CreatedByUserId,
    AutomationTriggerMatchMode MatchMode);

internal sealed record TriggerRow(
    Guid Id, Guid AutomationId, string TriggerTypeId, string ConfigurationJson, bool IsEnabled);
