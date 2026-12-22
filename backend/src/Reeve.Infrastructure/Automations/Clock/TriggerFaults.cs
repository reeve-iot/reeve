using System.Text.Json;
using Reeve.Infrastructure.Automations.Matching;

namespace Reeve.Infrastructure.Automations.Clock;

internal static class TriggerFaults
{
    public static string? Of(string triggerTypeId, string configurationJson)
    {
        try
        {
            var config = TriggerConfiguration.Parse(configurationJson);
            if (ClockSchedule.IsScheduled(triggerTypeId))
            {
                ClockSchedule.Parse(triggerTypeId, config);
            }
            else if (BuiltInTriggerTypes.IsDeviceBound(triggerTypeId))
            {
                AutomationTriggerIndex.Check(triggerTypeId, config);
            }

            return null;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException)
        {
            return exception.Message;
        }
    }
}
