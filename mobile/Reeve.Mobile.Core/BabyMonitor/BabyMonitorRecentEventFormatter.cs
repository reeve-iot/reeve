using System.Globalization;
using Reeve.Contracts;

namespace Reeve.Mobile.Core.BabyMonitor;

public static class BabyMonitorRecentEventFormatter
{
    public static IReadOnlyList<string> Lines(IReadOnlyCollection<BabyMonitorRecentEventResponse>? events, TimeZoneInfo zone)
    {
        if (events is null || events.Count == 0)
        {
            return [];
        }

        var lines = new List<string>();
        var openStart = -1;
        var acknowledgedStart = false;
        foreach (var item in events.OrderBy(item => item.AtUtc))
        {
            var time = TimeZoneInfo.ConvertTime(item.AtUtc, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
            var who = string.IsNullOrWhiteSpace(item.UserDisplayName) ? "someone" : item.UserDisplayName;
            switch (item.Kind)
            {
                case BabyMonitorRecentEventKinds.EpisodeStarted:
                    lines.Add($"{time} {(item.Trigger == BabyMonitorTriggers.Motion ? "movement" : "crying")}");
                    openStart = lines.Count - 1;
                    acknowledgedStart = false;
                    break;
                case BabyMonitorRecentEventKinds.Acknowledged when openStart >= 0 && !acknowledgedStart:
                    lines[openStart] += $" — acknowledged by {who}";
                    acknowledgedStart = true;
                    break;
                case BabyMonitorRecentEventKinds.Acknowledged:
                    lines.Add($"{time} acknowledged by {who}");
                    break;
                case BabyMonitorRecentEventKinds.Ended:
                    lines.Add($"{time} calm again");
                    openStart = -1;
                    break;
                case BabyMonitorRecentEventKinds.SessionStarted:
                    lines.Add($"{time} {who} started monitoring");
                    break;
            }
        }

        lines.Reverse();
        return lines;
    }
}
