using Reeve.Contracts;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.BabyMonitor;

public sealed record BabyMonitorEntryLine(string Text, TileTone Tone);

public static class BabyMonitorEntryStatus
{
    public static BabyMonitorEntryLine Describe(
        IReadOnlyList<BabyMonitorMyProfileResponse> rooms,
        IReadOnlyList<MonitorSessionView> sessions)
    {
        ArgumentNullException.ThrowIfNull(rooms);
        ArgumentNullException.ThrowIfNull(sessions);

        var running = sessions.Where(session => session.Phase != MonitorPhase.Off).ToList();
        foreach (var (phase, word, tone) in new[]
        {
            (MonitorPhase.Alarming, "Alarm", TileTone.Err),
            (MonitorPhase.ConnectionLost, "Connection lost", TileTone.Warn),
            (MonitorPhase.Active, "Watching", TileTone.Ok),
            (MonitorPhase.Starting, "Starting", TileTone.Ok),
        })
        {
            var matching = running.Where(session => session.Phase == phase).ToList();
            if (matching.Count > 0)
            {
                return new BabyMonitorEntryLine($"{word} · {Where(matching.Select(session => session.ProfileName).ToList())}", tone);
            }
        }

        return rooms.Count == 0
            ? new BabyMonitorEntryLine(string.Empty, TileTone.None)
            : new BabyMonitorEntryLine($"Ready · {Where(rooms.Select(room => room.Name).ToList())}", TileTone.Ok);
    }

    private static string Where(IReadOnlyList<string> names) =>
        names.Count == 1 ? names[0] : $"{names.Count} rooms";
}
