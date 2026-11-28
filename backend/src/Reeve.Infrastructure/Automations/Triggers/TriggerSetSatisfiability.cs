namespace Reeve.Infrastructure.Automations.Triggers;

public static class TriggerSetSatisfiability
{
    public static string? DescribeRefusal(
        TriggerStateConditionRegistry conditions,
        Domain.Entities.AutomationTriggerMatchMode matchMode,
        IEnumerable<(string TriggerTypeId, string? ConfigurationJson)> triggers)
    {
        if (matchMode != Domain.Entities.AutomationTriggerMatchMode.All)
        {
            return null;
        }

        var events = triggers
            .Where(trigger => !DescribesState(conditions, trigger.TriggerTypeId, trigger.ConfigurationJson))
            .Select(trigger => trigger.TriggerTypeId)
            .ToList();

        if (events.Count <= 1)
        {
            return null;
        }

        return $"An all-match automation can hold at most one event trigger, and this one holds {events.Count} "
            + $"({string.Join(", ", events)}). Two events never happen at the same moment, so the set could never "
            + "be satisfied. Keep one event and make the rest state conditions, or set the match mode to 'Any'.";
    }

    public static bool DescribesState(
        TriggerStateConditionRegistry conditions,
        string triggerTypeId,
        string? configurationJson)
    {
        var condition = conditions.Find(triggerTypeId);
        if (condition is null)
        {
            return false;
        }

        try
        {
            return condition.DescribesState(TriggerSyncRunner.ParseTriggerConfiguration(configurationJson));
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}
