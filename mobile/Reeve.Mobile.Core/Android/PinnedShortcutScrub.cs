using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.Android;

public sealed record PinnedShortcutSnapshot(string Id, string? ShortLabel, bool IsEnabled);

public sealed record PinnedShortcutRestore(
    string Id,
    string ShortLabel,
    string LongLabel,
    Guid DeviceId,
    int? ChannelIndex);

public sealed record PinnedScrubResult(bool Enumerated, int PinnedCount, bool Relabelled, bool Disabled)
{
    public static PinnedScrubResult NotEnumerated { get; } = new(false, 0, false, false);

    public static PinnedScrubResult NothingPinned { get; } = new(true, 0, true, true);

    public bool Scrubbed => Enumerated && (PinnedCount == 0 || Disabled);

    public bool Failed => !Scrubbed;
}

public sealed record PinnedEnableResult(IReadOnlyList<string> Unrestored)
{
    public static PinnedEnableResult Nothing { get; } = new([]);

    public bool RestoreOutstanding => Unrestored.Count > 0;
}

public interface IPinnedShortcutSurface
{
    IReadOnlyList<PinnedShortcutSnapshot> ReadPinned();

    bool Relabel(IReadOnlyList<string> ids, string message);

    void Disable(IReadOnlyList<string> ids, string message);

    void Enable(IReadOnlyList<string> ids);

    bool Restore(IReadOnlyList<PinnedShortcutRestore> entries);
}

public static class PinnedShortcutScrub
{
    public static PinnedScrubResult Disable(IPinnedShortcutSurface surface, string message, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(surface);

        var reason = Neutral(message);

        List<string> ids;
        try
        {
            ids = Ids(surface.ReadPinned());
        }
        catch (Exception ex)
        {
            log?.Invoke(
                $"PinnedShortcutScrub: enumerating the pinned shortcuts failed — {ex.GetType().Name}: {ex.Message}. " +
                "NOTHING was scrubbed: every pinned copy is still launchable and still carries the previous " +
                "session's name and deep link.");
            return PinnedScrubResult.NotEnumerated;
        }

        if (ids.Count == 0)
        {
            return PinnedScrubResult.NothingPinned;
        }

        var relabelled = TryRelabel(surface, ids, reason, log);
        if (!relabelled)
        {
            log?.Invoke(
                $"PinnedShortcutScrub: {ids.Count} pinned shortcut(s) could not be relabelled — they stay on the " +
                "launcher showing the previous session's name until the next sign-in relabels them. They are " +
                "still being disabled, so they are not launchable.");
        }

        var disabled = TryDisable(surface, ids, reason, log);

        return new PinnedScrubResult(true, ids.Count, relabelled, disabled);
    }

    public static PinnedEnableResult Enable(
        IPinnedShortcutSurface surface,
        string message,
        IReadOnlyList<ShortcutEntry>? visible = null,
        Action<string>? log = null,
        bool babyMonitorOffered = false)
    {
        ArgumentNullException.ThrowIfNull(surface);

        var neutral = Neutral(message);

        IReadOnlyList<PinnedShortcutSnapshot> read;
        try
        {
            read = surface.ReadPinned() ?? [];
        }
        catch (Exception ex)
        {
            log?.Invoke(
                $"PinnedShortcutScrub: enumerating the pinned shortcuts failed — {ex.GetType().Name}: {ex.Message}. " +
                "No pinned copy could be restored or re-enabled this sign-in; the next one re-attempts it.");
            return PinnedEnableResult.Nothing;
        }

        var pinned = read
            .Where(copy => copy is not null && !string.IsNullOrWhiteSpace(copy.Id))
            .ToList();
        if (pinned.Count == 0)
        {
            return PinnedEnableResult.Nothing;
        }

        var plan = RestoreIndex.Build(visible);

        var buckets = new EnableBuckets();

        foreach (var copy in pinned)
        {
            Classify(copy, neutral, plan, babyMonitorOffered, log, buckets);
        }

        return ApplyEnable(surface, buckets, neutral, log);
    }

    private sealed class EnableBuckets
    {
        public List<PinnedShortcutRestore> Restore { get; } = [];
        public List<string> EnableIds { get; } = [];
        public List<string> Neutralise { get; } = [];
        public List<string> DisableIds { get; } = [];
        public List<string> Unscrubbed { get; } = [];
        public List<string> Unrestored { get; } = [];
    }

    private static void Classify(
        PinnedShortcutSnapshot copy,
        string neutral,
        RestoreIndex? plan,
        bool babyMonitorOffered,
        Action<string>? log,
        EnableBuckets buckets)
    {
        var isNeutral = string.Equals(copy.ShortLabel, neutral, StringComparison.Ordinal);

        if (copy.Id == BabyMonitorShortcuts.ReservedId)
        {
            if (babyMonitorOffered)
            {
                buckets.Restore.Add(new PinnedShortcutRestore(copy.Id, BabyMonitorShortcuts.Label, BabyMonitorShortcuts.Label, Guid.Empty, null));
                buckets.EnableIds.Add(copy.Id);
                return;
            }

            NeutraliseAndDisable(copy, isNeutral, buckets);
            return;
        }

        var parsed = DeviceControlGangs.TryParseControlId(copy.Id, out var deviceId, out var channelIndex);
        if (plan is null || !parsed)
        {
            ClassifyUnresolvable(copy, isNeutral, parsed, buckets);
            return;
        }

        if (plan.TryResolve(copy.Id, deviceId, channelIndex, out var instruction))
        {
            if (instruction is not null)
            {
                buckets.Restore.Add(instruction);
            }
            else
            {
                log?.Invoke(
                    $"PinnedShortcutScrub: pinned shortcut '{copy.Id}' addresses a visible device through a " +
                    "gang that no longer resolves — re-enabling it without restoring its label.");
            }

            buckets.EnableIds.Add(copy.Id);
            return;
        }

        NeutraliseAndDisable(copy, isNeutral, buckets);
    }

    private static void NeutraliseAndDisable(PinnedShortcutSnapshot copy, bool isNeutral, EnableBuckets buckets)
    {
        if (!isNeutral)
        {
            buckets.Neutralise.Add(copy.Id);
        }

        if (copy.IsEnabled)
        {
            buckets.DisableIds.Add(copy.Id);
        }
    }

    private static void ClassifyUnresolvable(PinnedShortcutSnapshot copy, bool isNeutral, bool parsed, EnableBuckets buckets)
    {
        if (isNeutral)
        {
            buckets.EnableIds.Add(copy.Id);

            if (parsed)
            {
                buckets.Unrestored.Add(copy.Id);
            }
        }
        else if (!copy.IsEnabled)
        {
            buckets.Unscrubbed.Add(copy.Id);
        }
    }

    private static PinnedEnableResult ApplyEnable(
        IPinnedShortcutSurface surface,
        EnableBuckets buckets,
        string neutral,
        Action<string>? log)
    {
        var neutralise = buckets.Neutralise;
        var disable = buckets.DisableIds;
        var unscrubbed = buckets.Unscrubbed;
        var restore = buckets.Restore;
        var enable = buckets.EnableIds;
        var unrestored = buckets.Unrestored;

        if (neutralise.Count > 0 && !TryRelabel(surface, neutralise, neutral, log))
        {
            log?.Invoke(
                $"PinnedShortcutScrub: {neutralise.Count} pinned shortcut(s) name a device this session cannot " +
                "see and could not be relabelled — they are being left non-launchable and the next sign-in " +
                "re-attempts the relabel.");
        }

        if (disable.Count > 0)
        {
            log?.Invoke(
                $"PinnedShortcutScrub: {disable.Count} pinned shortcut(s) were still LIVE while naming a device " +
                "this session cannot see — a previous sign-out scrub never reached them. Disabling them now.");
            TryDisable(surface, disable, neutral, log);
        }

        if (unscrubbed.Count > 0)
        {
            RepairUnscrubbed(surface, unscrubbed, neutral, log, enable, unrestored);
        }

        if (restore.Count > 0 && !TryRestore(surface, restore, log))
        {
            log?.Invoke(
                $"PinnedShortcutScrub: {restore.Count} pinned shortcut(s) could not be restored to their real " +
                "labels — they stay neutral until the next sign-in or re-publish rewrites them. They are still " +
                "being re-enabled: they address devices this session can see.");

            unrestored.AddRange(restore.Select(entry => entry.Id).Where(id => id != BabyMonitorShortcuts.ReservedId));
        }

        if (enable.Count > 0)
        {
            surface.Enable(enable);
        }

        if (unrestored.Count == 0)
        {
            return PinnedEnableResult.Nothing;
        }

        log?.Invoke(
            $"PinnedShortcutScrub: {unrestored.Count} pinned shortcut(s) are live again but still read the " +
            "signed-out message and carry no deep link — there was no device list to restore them from. The " +
            "next successful device fetch on this session must re-run the restore.");

        return new PinnedEnableResult(unrestored);
    }

    private static void RepairUnscrubbed(
        IPinnedShortcutSurface surface,
        List<string> unscrubbed,
        string neutral,
        Action<string>? log,
        List<string> enable,
        List<string> unrestored)
    {
        if (TryRelabel(surface, unscrubbed, neutral, log))
        {
            enable.AddRange(unscrubbed);

            unrestored.AddRange(unscrubbed.Where(Repairable));
        }
        else
        {
            log?.Invoke(
                $"PinnedShortcutScrub: {unscrubbed.Count} pinned shortcut(s) still carry a previous session's " +
                "label and could not be relabelled — leaving them DISABLED rather than handing this user a " +
                "live tile naming (and deep-linking into) somebody else's device.");
        }
    }

    private static bool TryRelabel(
        IPinnedShortcutSurface surface,
        IReadOnlyList<string> ids,
        string message,
        Action<string>? log)
    {
        try
        {
            return surface.Relabel(ids, message);
        }
        catch (Exception ex)
        {
            log?.Invoke($"PinnedShortcutScrub: relabelling the pinned shortcuts failed — {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryRestore(
        IPinnedShortcutSurface surface,
        IReadOnlyList<PinnedShortcutRestore> entries,
        Action<string>? log)
    {
        try
        {
            return surface.Restore(entries);
        }
        catch (Exception ex)
        {
            log?.Invoke($"PinnedShortcutScrub: restoring the pinned shortcuts failed — {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryDisable(
        IPinnedShortcutSurface surface,
        IReadOnlyList<string> ids,
        string message,
        Action<string>? log)
    {
        try
        {
            surface.Disable(ids, message);
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke(
                $"PinnedShortcutScrub: disabling {ids.Count} pinned shortcut(s) failed — " +
                $"{ex.GetType().Name}: {ex.Message}. They are STILL LAUNCHABLE on the launcher.");
            return false;
        }
    }

    private static bool Repairable(string id) =>
        DeviceControlGangs.TryParseControlId(id, out _, out _);

    private static string Neutral(string message) =>
        string.IsNullOrWhiteSpace(message) ? Navigation.SessionSurfaceCoordinator.SignedOutMessage : message;

    private static List<string> Ids(IReadOnlyList<PinnedShortcutSnapshot>? pinned) =>
        (pinned ?? [])
            .Where(copy => copy is not null && !string.IsNullOrWhiteSpace(copy.Id))
            .Select(copy => copy.Id)
            .ToList();

    private sealed class RestoreIndex
    {
        private readonly Dictionary<string, PinnedShortcutRestore> byId;
        private readonly Dictionary<Guid, List<PinnedShortcutRestore>> byDevice;

        private RestoreIndex(
            Dictionary<string, PinnedShortcutRestore> byId,
            Dictionary<Guid, List<PinnedShortcutRestore>> byDevice)
        {
            this.byId = byId;
            this.byDevice = byDevice;
        }

        private static string ControlId(Guid deviceId, int? channelIndex) =>
            channelIndex is int index
                ? DeviceControlGangs.FormatControlId(deviceId, index)
                : deviceId.ToString();

        public static RestoreIndex? Build(IReadOnlyList<ShortcutEntry>? visible)
        {
            if (visible is null)
            {
                return null;
            }

            var byId = new Dictionary<string, PinnedShortcutRestore>(StringComparer.Ordinal);
            var byDevice = new Dictionary<Guid, List<PinnedShortcutRestore>>();

            foreach (var entry in visible)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.ShortLabel))
                {
                    continue;
                }

                var id = ControlId(entry.DeviceId, entry.ChannelIndex);
                var instruction = new PinnedShortcutRestore(
                    id,
                    entry.ShortLabel,
                    string.IsNullOrWhiteSpace(entry.LongLabel) ? entry.ShortLabel : entry.LongLabel,
                    entry.DeviceId,
                    entry.ChannelIndex);

                byId[id] = instruction;
                if (!byDevice.TryGetValue(entry.DeviceId, out var forDevice))
                {
                    forDevice = [];
                    byDevice[entry.DeviceId] = forDevice;
                }

                forDevice.Add(instruction);
            }

            return new RestoreIndex(byId, byDevice);
        }

        public bool TryResolve(
            string id,
            Guid deviceId,
            int? channelIndex,
            out PinnedShortcutRestore? instruction)
        {
            if (byId.TryGetValue(id, out var exact))
            {
                instruction = exact with { Id = id, DeviceId = deviceId, ChannelIndex = channelIndex };
                return true;
            }

            if (!byDevice.TryGetValue(deviceId, out var forDevice))
            {
                instruction = null;
                return false;
            }

            var sole = forDevice.Count == 1 ? forDevice[0] : null;
            instruction = sole is not null && sole.ChannelIndex == channelIndex
                ? sole with { Id = id, DeviceId = deviceId, ChannelIndex = channelIndex }
                : null;
            return true;
        }
    }
}
