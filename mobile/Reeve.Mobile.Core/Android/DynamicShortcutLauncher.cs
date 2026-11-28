using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.Android;

public sealed record DynamicShortcutSnapshot(string Id, int Rank);

public interface IDynamicShortcutSurface
{
    bool IsRateLimited();

    IReadOnlyList<DynamicShortcutSnapshot> ReadDynamic();

    void RemoveDynamic(IReadOnlyList<string> ids);

    bool PushDevice(ShortcutEntry entry);

    bool PushBabyMonitor();

    PinnedShortcutSnapshot? ReadPinnedBabyMonitor();

    void RefreshPinnedBabyMonitor();

    void EnablePinnedBabyMonitor();

    void DisablePinnedBabyMonitor();
}

public static class DynamicShortcutLauncher
{
    public static string ShortcutIdFor(ShortcutEntry entry) =>
        entry.ChannelIndex is int index
            ? DeviceControlGangs.FormatControlId(entry.DeviceId, index)
            : entry.DeviceId.ToString();

    public static void Publish(
        IDynamicShortcutSurface surface,
        IReadOnlyList<ShortcutEntry> entries,
        bool babyMonitorOffered,
        Func<bool> sessionCurrent,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(sessionCurrent);

        var ordered = (entries ?? [])
            .Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.ShortLabel))
            .OrderBy(entry => entry.RankIndex)
            .Take(DynamicShortcutPlan.MaxDynamicShortcuts - (babyMonitorOffered ? 1 : 0))
            .ToArray();

        if (ordered.Length > 0 && !sessionCurrent())
        {
            log?.Invoke(
                "ReeveShortcutPublisher: the shortcut push was refused — the session changed while the plan " +
                "was being built. The previous session's favourites are not going back on the launcher.");
            return;
        }

        var keep = ordered.Select(ShortcutIdFor).ToHashSet(StringComparer.Ordinal);
        keep.Add(BabyMonitorShortcuts.ReservedId);
        var stale = surface.ReadDynamic()
            .Select(shortcut => shortcut.Id)
            .Where(id => id is { Length: > 0 } && !keep.Contains(id))
            .ToList();
        if (stale.Count > 0)
        {
            surface.RemoveDynamic(stale);
        }

        var limited = surface.IsRateLimited();
        if (limited)
        {
            log?.Invoke("ReeveShortcutPublisher: shortcut rate limiting is active — skipping this push.");
        }
        else
        {
            foreach (var entry in ordered)
            {
                if (!surface.PushDevice(entry))
                {
                    log?.Invoke($"ReeveShortcutPublisher: the platform refused shortcut '{ShortcutIdFor(entry)}'.");
                }
            }
        }

        ApplyBabyMonitor(surface, babyMonitorOffered, limited, sessionCurrent, log);
    }

    public static void SetOffered(
        IDynamicShortcutSurface surface,
        bool offered,
        Func<bool> sessionCurrent,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(sessionCurrent);

        if (offered)
        {
            if (!sessionCurrent())
            {
                return;
            }

            var devices = surface.ReadDynamic()
                .Where(shortcut => shortcut.Id != BabyMonitorShortcuts.ReservedId)
                .OrderBy(shortcut => shortcut.Rank)
                .ToList();
            var room = DynamicShortcutPlan.MaxDynamicShortcuts - 1;
            if (devices.Count > room)
            {
                surface.RemoveDynamic(devices.Skip(room).Select(shortcut => shortcut.Id).ToList());
            }
        }

        ApplyBabyMonitor(surface, offered, surface.IsRateLimited(), sessionCurrent, log);
    }

    private static void ApplyBabyMonitor(
        IDynamicShortcutSurface surface,
        bool offered,
        bool limited,
        Func<bool> sessionCurrent,
        Action<string>? log)
    {
        var pinned = surface.ReadPinnedBabyMonitor();
        if (!offered)
        {
            surface.RemoveDynamic([BabyMonitorShortcuts.ReservedId]);
            if (pinned is { IsEnabled: true })
            {
                surface.DisablePinnedBabyMonitor();
            }

            return;
        }

        if (limited || !sessionCurrent())
        {
            return;
        }

        if (!surface.PushBabyMonitor())
        {
            log?.Invoke("ReeveShortcutPublisher: the platform refused the baby monitor shortcut.");
        }

        if (pinned is not null)
        {
            surface.RefreshPinnedBabyMonitor();
            if (!pinned.IsEnabled)
            {
                surface.EnablePinnedBabyMonitor();
            }
        }
    }
}
