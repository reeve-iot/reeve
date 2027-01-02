using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Contracts;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Automations;

internal enum AutomationChange
{
    Nothing,
    Labels,
    Behaviour,
}

internal abstract record TriggerDraft
{
    internal sealed record Keep : TriggerDraft;

    internal sealed record Replace(IReadOnlyCollection<UpdateAutomationTriggerItem> Items) : TriggerDraft;

    internal sealed record Add(UpdateAutomationTriggerItem Item) : TriggerDraft;

    internal sealed record Edit(UpdateAutomationTriggerItem Item) : TriggerDraft;

    internal sealed record Remove(Guid TriggerId) : TriggerDraft;

    public bool SavesTheAutomation => this is Keep or Replace;

    public IReadOnlyList<UpdateAutomationTriggerItem> Listed => this switch
    {
        Replace replace => [.. replace.Items],
        Add add => [add.Item],
        Edit edit => [edit.Item],
        Keep or Remove => [],
        _ => throw new InvalidOperationException($"The trigger change {GetType().Name} lists no triggers."),
    };

    public IReadOnlyList<Guid> Dropped(Automation current) => this switch
    {
        Replace replace => current.Triggers.Select(trigger => trigger.Id)
            .Except(replace.Items.Select(item => item.Id).OfType<Guid>()).ToArray(),
        Remove remove => [remove.TriggerId],
        Keep or Add or Edit => [],
        _ => throw new InvalidOperationException($"The trigger change {GetType().Name} drops no triggers."),
    };

    public IEnumerable<(string TriggerTypeId, string? ConfigurationJson)>? SatisfiabilitySet(Automation current)
    {
        var listed = Listed.Select(item => (item.TriggerTypeId, (string?)item.ConfigurationJson));
        var enabled = current.Triggers.Where(trigger => trigger.IsEnabled);
        return this switch
        {
            Replace => listed,
            Keep => enabled.Select(Shape),
            Add => enabled.Select(Shape).Concat(listed),
            Edit edit => enabled.Where(trigger => trigger.Id != edit.Item.Id).Select(Shape).Concat(listed),
            Remove => null,
            _ => throw new InvalidOperationException($"The trigger change {GetType().Name} has no satisfiability rule."),
        };
    }

    private static (string TriggerTypeId, string? ConfigurationJson) Shape(AutomationTrigger trigger) =>
        (trigger.TriggerTypeId, trigger.ConfigurationJson);
}

internal sealed record AutomationDraft(
    string Name,
    string? Description,
    Guid? FolderId,
    Guid WorkflowId,
    string? InputParametersJson,
    AutomationTriggerMatchMode MatchMode,
    TriggerDraft Triggers)
{
    public static AutomationDraft Of(Automation current, TriggerDraft triggers) => new(
        current.Name, current.Description, current.FolderId, current.WorkflowId, current.InputParametersJson,
        current.TriggerMatchMode, triggers);

    public AutomationChange Against(Automation current, Func<AutomationTrigger, UpdateAutomationTriggerItem, bool> keeps) =>
        ChangesBehaviour(current, keeps) ? AutomationChange.Behaviour : LabelsAgainst(current);

    public AutomationChange LabelsAgainst(Automation current) =>
        current.HasLabels(Name, Description, FolderId) ? AutomationChange.Nothing : AutomationChange.Labels;

    public bool ForgetsInputsBaseline(Automation current) =>
        Triggers.SavesTheAutomation && current.Holds.Any(hold => hold.InputsBaselineJson is not null);

    private bool ChangesBehaviour(Automation current, Func<AutomationTrigger, UpdateAutomationTriggerItem, bool> keeps) =>
        WorkflowId != current.WorkflowId
        || MatchMode != current.TriggerMatchMode
        || Triggers.Dropped(current).Count > 0
        || !SameJson(InputParametersJson, current.InputParametersJson)
        || ForgetsInputsBaseline(current)
        || !KeepsAll(current, keeps);

    private bool KeepsAll(Automation current, Func<AutomationTrigger, UpdateAutomationTriggerItem, bool> keeps)
    {
        var existing = current.Triggers.ToDictionary(trigger => trigger.Id);
        var claimed = new HashSet<Guid>();
        return Triggers.Listed.All(item => item.Id is { } id && claimed.Add(id)
            && existing.TryGetValue(id, out var trigger) && keeps(trigger, item));
    }

    public static bool SameJson(string? left, string? right)
    {
        var first = string.IsNullOrWhiteSpace(left) ? null : left.Trim();
        var second = string.IsNullOrWhiteSpace(right) ? null : right.Trim();
        if (string.Equals(first, second, StringComparison.Ordinal)) return true;
        if (first is null || second is null) return false;
        try
        {
            return JsonNode.DeepEquals(JsonNode.Parse(first), JsonNode.Parse(second));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
