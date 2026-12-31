using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices.MissingReferences;

internal static class RemovedDeviceStopPlan
{
    private const string TriggerPrefix = "trigger:";

    public static IReadOnlyList<MissingReference> Blocking(Automation automation, IEnumerable<MissingReference> deviceMisses) =>
        Blocking(automation.TriggerMatchMode, automation.Triggers.Where(trigger => trigger.IsEnabled).Select(trigger => trigger.Id), deviceMisses);

    public static IReadOnlyList<MissingReference> Blocking(AutomationTriggerMatchMode matchMode, IEnumerable<Guid> enabledTriggerIds,
        IEnumerable<MissingReference> deviceMisses)
    {
        var misses = deviceMisses.ToList();
        var inRun = misses.Where(miss => !miss.Location.StartsWith(TriggerPrefix, StringComparison.Ordinal)).ToList();
        var armable = enabledTriggerIds.Select(id => $"{TriggerPrefix}{id}").ToHashSet();
        var deadTriggers = misses.Where(miss => armable.Contains(miss.Location)).ToList();
        var dead = deadTriggers.Select(miss => miss.Location).ToHashSet();
        var neverFires = dead.Count > 0 && (matchMode == AutomationTriggerMatchMode.All || dead.SetEquals(armable));
        return neverFires ? [.. inRun, .. deadTriggers] : inRun;
    }

    public static string Detail(IEnumerable<Guid> deviceIds, Func<Guid, string?> nameOf)
    {
        var removed = deviceIds.Distinct().Select(id => (Id: id, Name: nameOf(id))).OrderBy(device => device.Name is null).ThenBy(device => device.Id).ToArray();
        var first = string.IsNullOrWhiteSpace(removed[0].Name) ? removed[0].Id.ToString("D") : $"'{removed[0].Name}'";
        return removed.Length == 1 ? $"Device {first} was removed." : $"Device {first} and {removed.Length - 1} more were removed.";
    }
}
