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
    internal sealed record Keep : TriggerDraft
    {
        public override bool SavesTheAutomation => true;

        public override IReadOnlyList<UpdateAutomationTriggerItem> Listed() => [];

        public override IReadOnlyList<Guid> Dropped(Automation current) => [];

        public override IEnumerable<(string TriggerTypeId, string? ConfigurationJson)>? SatisfiabilitySet(Automation current) =>
            Enabled(current).Select(Shape);
    }

    internal sealed record Replace(IReadOnlyCollection<UpdateAutomationTriggerItem> Items) : TriggerDraft
    {
        public override bool SavesTheAutomation => true;

        public override IReadOnlyList<UpdateAutomationTriggerItem> Listed() => [.. Items];

        public override IReadOnlyList<Guid> Dropped(Automation current) =>
            current.Triggers.Select(trigger => trigger.Id).Except(Items.Select(item => item.Id).OfType<Guid>()).ToArray();

        public override IEnumerable<(string TriggerTypeId, string? ConfigurationJson)>? SatisfiabilitySet(Automation current) =>
            Items.Select(Shape);
    }

    internal sealed record Add(UpdateAutomationTriggerItem Item) : TriggerDraft
    {
        public override bool SavesTheAutomation => false;

        public override IReadOnlyList<UpdateAutomationTriggerItem> Listed() => [Item];

        public override IReadOnlyList<Guid> Dropped(Automation current) => [];

        public override IEnumerable<(string TriggerTypeId, string? ConfigurationJson)>? SatisfiabilitySet(Automation current) =>
            Enabled(current).Select(Shape).Append(Shape(Item));
    }

    internal sealed record Edit(UpdateAutomationTriggerItem Item) : TriggerDraft
    {
        public override bool SavesTheAutomation => false;

        public override IReadOnlyList<UpdateAutomationTriggerItem> Listed() => [Item];

        public override IReadOnlyList<Guid> Dropped(Automation current) => [];

        public override IEnumerable<(string TriggerTypeId, string? ConfigurationJson)>? SatisfiabilitySet(Automation current) =>
            Enabled(current).Where(trigger => trigger.Id != Item.Id).Select(Shape).Append(Shape(Item));
    }

    internal sealed record Remove(Guid TriggerId) : TriggerDraft
    {
        public override bool SavesTheAutomation => false;

        public override IReadOnlyList<UpdateAutomationTriggerItem> Listed() => [];

        public override IReadOnlyList<Guid> Dropped(Automation current) => [TriggerId];

        public override IEnumerable<(string TriggerTypeId, string? ConfigurationJson)>? SatisfiabilitySet(Automation current) => null;
    }

    public abstract bool SavesTheAutomation { get; }

    public abstract IReadOnlyList<UpdateAutomationTriggerItem> Listed();

    public abstract IReadOnlyList<Guid> Dropped(Automation current);

    public abstract IEnumerable<(string TriggerTypeId, string? ConfigurationJson)>? SatisfiabilitySet(Automation current);

    private static IEnumerable<AutomationTrigger> Enabled(Automation current) => current.Triggers.Where(trigger => trigger.IsEnabled);

    private static (string TriggerTypeId, string? ConfigurationJson) Shape(AutomationTrigger trigger) =>
        (trigger.TriggerTypeId, trigger.ConfigurationJson);

    private static (string TriggerTypeId, string? ConfigurationJson) Shape(UpdateAutomationTriggerItem item) =>
        (item.TriggerTypeId, item.ConfigurationJson);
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
        return Triggers.Listed().All(item => item.Id is { } id && claimed.Add(id)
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
