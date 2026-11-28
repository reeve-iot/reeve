using Android.Content;
using AndroidX.Core.Content.PM;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Platforms.Android;

public sealed class ReeveShortcutPublisher : IShortcutPublisher, IBabyMonitorShortcut, IDisposable
{
    public static readonly TimeSpan ResolveVisibleShortcutsTimeout = TimeSpan.FromSeconds(20);

    private readonly Context context;
    private readonly IFavouritesChangeSignal? favouritesChangeSignal;
    private readonly ISessionService? sessionService;
    private readonly IFavouritesService? favouritesService;
    private readonly IReeveApiClient? apiClient;
    private readonly DynamicShortcutCoalescer coalescer;
    private readonly Action<string> log;
    private bool disposed;

    private volatile bool babyMonitorOffered;

    private volatile bool pinnedRestoreOutstanding;

    private int sessionEpoch;

    private volatile int planEpoch;

    public ReeveShortcutPublisher(
        IFavouritesChangeSignal? favouritesChangeSignal = null,
        ISessionService? sessionService = null,
        IFavouritesService? favouritesService = null,
        IReeveApiClient? apiClient = null,
        Context? context = null,
        TimeSpan? coalescingWindow = null,
        Action<string>? log = null)
    {
        this.log = log ?? (message => System.Diagnostics.Debug.WriteLine(message));
        this.context = context ?? global::Android.App.Application.Context;
        this.favouritesChangeSignal = favouritesChangeSignal ?? Resolve<IFavouritesChangeSignal>();
        this.sessionService = sessionService ?? Resolve<ISessionService>();
        this.favouritesService = favouritesService ?? Resolve<IFavouritesService>();
        this.apiClient = apiClient ?? Resolve<IReeveApiClient>();

        coalescer = new DynamicShortcutCoalescer(BuildPlanAsync, ApplyPlanAsync, coalescingWindow);

        if (this.favouritesChangeSignal is null)
        {
            log2("favourites change signal");
        }
        else
        {
            this.favouritesChangeSignal.Changed += OnFavouritesChanged;
        }

        if (this.sessionService is null)
        {
            log2("session service");
        }
        else
        {
            this.sessionService.SessionChanged += OnSessionChanged;
        }

        void log2(string collaborator) =>
            this.log($"ReeveShortcutPublisher: {collaborator} is not registered — shortcuts will not auto-refresh.");
    }

    public Task Completion { get; private set; } = Task.CompletedTask;

    public Task RequestRepublishAsync(CancellationToken ct = default)
    {
        if (disposed)
        {
            return Task.CompletedTask;
        }

        var pending = coalescer.RequestAsync(ct);
        Completion = pending;
        return pending;
    }

    private Task PublishUnderEpochAsync(IReadOnlyList<ShortcutEntry> entries, int epoch)
    {
        var offered = babyMonitorOffered;
        return RunOffThreadAsync(() => DynamicShortcutLauncher.Publish(
            new PlatformDynamicShortcutSurface(this), entries, offered, () => SessionStillCurrent(epoch), log));
    }

    public Task SetOfferedAsync(bool offered)
    {
        if (disposed)
        {
            return Task.CompletedTask;
        }

        var epoch = CurrentEpoch();
        if (offered && !SessionStillCurrent(epoch))
        {
            return Task.CompletedTask;
        }

        babyMonitorOffered = offered;
        return RunOffThreadAsync(() =>
        {
            DynamicShortcutLauncher.SetOffered(
                new PlatformDynamicShortcutSurface(this), babyMonitorOffered, () => SessionStillCurrent(epoch), log);
            if (!babyMonitorOffered)
            {
                _ = RequestRepublishAsync();
            }
        });
    }

    public Task RemoveAllAsync()
    {
        Interlocked.Increment(ref sessionEpoch);

        babyMonitorOffered = false;
        return RunOffThreadAsync(() => ShortcutManagerCompat.RemoveAllDynamicShortcuts(context));
    }

    public Task DisablePinnedAsync(string message) => RunOffThreadStrictAsync(() =>
    {
        Interlocked.Increment(ref sessionEpoch);

        babyMonitorOffered = false;

        var result = PinnedShortcutScrub.Disable(new PlatformPinnedShortcutSurface(this), message, log);
        if (result.Failed)
        {
            throw new InvalidOperationException(
                "The pinned-shortcut scrub did not land: " +
                (result.Enumerated
                    ? $"{result.PinnedCount} pinned copy/copies could not be disabled."
                    : "the pinned set could not be enumerated.") +
                " The previous session's pinned tiles are still launchable.");
        }
    });

    public Task EnablePinnedAsync() => Task.Run(async () =>
    {
        try
        {
            var epoch = CurrentEpoch();
            var visible = await ResolveVisibleShortcutsAsync().ConfigureAwait(false);

            if (epoch != CurrentEpoch() || sessionService is { IsAuthenticated: false })
            {
                log(
                    "ReeveShortcutPublisher: the pinned restore was refused — the session changed while the " +
                    "visible-device list was on the wire. The scrubbed copies stay neutral and disabled.");
                return;
            }

            var result = PinnedShortcutScrub.Enable(
                new PlatformPinnedShortcutSurface(this),
                SessionSurfaceCoordinator.SignedOutMessage,
                visible,
                log,
                babyMonitorOffered);

            pinnedRestoreOutstanding = result.RestoreOutstanding;
        }
        catch (Exception ex)
        {
            log($"ReeveShortcutPublisher: shortcut update failed — {ex.GetType().Name}: {ex.Message}");
        }
    });

    private async Task<IReadOnlyList<ShortcutEntry>?> ResolveVisibleShortcutsAsync()
    {
        if (apiClient is null)
        {
            log("ReeveShortcutPublisher: no API client — pinned shortcuts can be re-enabled but not restored.");
            return null;
        }

        try
        {
            using var resolveTimeout = new CancellationTokenSource(ResolveVisibleShortcutsTimeout);
            var devices = await apiClient.GetDevicesAsync(resolveTimeout.Token).ConfigureAwait(false);

            return devices
                .SelectMany(ToCandidates)
                .Select(candidate => new ShortcutEntry(
                    candidate.DeviceId,
                    candidate.ChannelIndex,
                    candidate.FriendlyName,
                    candidate.FriendlyName,
                    0))
                .ToArray();
        }
        catch (Exception ex)
        {
            log($"ReeveShortcutPublisher: could not resolve the visible devices — {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private sealed class PlatformPinnedShortcutSurface(ReeveShortcutPublisher owner) : IPinnedShortcutSurface
    {
        public IReadOnlyList<PinnedShortcutSnapshot> ReadPinned() =>
            owner.PinnedShortcuts()
                .Where(shortcut => shortcut.Id is { Length: > 0 })
                .Select(shortcut => new PinnedShortcutSnapshot(shortcut.Id!, shortcut.ShortLabel, shortcut.IsEnabled))
                .ToList();

        public bool Relabel(IReadOnlyList<string> ids, string message) =>
            ShortcutManagerCompat.UpdateShortcuts(
                owner.context,
                ids.Select(id => owner.NeutralPinnedShortcut(id, message)).ToList());

        public void Disable(IReadOnlyList<string> ids, string message) =>
            ShortcutManagerCompat.DisableShortcuts(owner.context, ids.ToList(), message);

        public void Enable(IReadOnlyList<string> ids)
        {
            var selected = ids.ToHashSet(StringComparer.Ordinal);
            var copies = owner.PinnedShortcuts()
                .Where(shortcut => shortcut.Id is { Length: > 0 } && selected.Contains(shortcut.Id!))
                .ToList();
            if (copies.Count == 0)
            {
                return;
            }

            ShortcutManagerCompat.EnableShortcuts(owner.context, copies);
        }

        public bool Restore(IReadOnlyList<PinnedShortcutRestore> entries) =>
            ShortcutManagerCompat.UpdateShortcuts(
                owner.context,
                entries
                    .Select(entry => entry.Id == BabyMonitorShortcuts.ReservedId
                        ? owner.BuildBabyMonitorShortcut()
                        : owner.BuildShortcut(new ShortcutEntry(
                            entry.DeviceId,
                            entry.ChannelIndex,
                            entry.ShortLabel,
                            entry.LongLabel,
                            0)))
                    .ToList());
    }

    private sealed class PlatformDynamicShortcutSurface(ReeveShortcutPublisher owner) : IDynamicShortcutSurface
    {
        public bool IsRateLimited() => owner.IsRateLimited();

        public IReadOnlyList<DynamicShortcutSnapshot> ReadDynamic() =>
            owner.DynamicShortcuts()
                .Where(shortcut => shortcut.Id is { Length: > 0 })
                .Select(shortcut => new DynamicShortcutSnapshot(shortcut.Id!, shortcut.Rank))
                .ToList();

        public void RemoveDynamic(IReadOnlyList<string> ids) =>
            ShortcutManagerCompat.RemoveDynamicShortcuts(owner.context, ids.ToList());

        public bool PushDevice(ShortcutEntry entry) =>
            ShortcutManagerCompat.PushDynamicShortcut(owner.context, owner.BuildShortcut(entry));

        public bool PushBabyMonitor() =>
            ShortcutManagerCompat.PushDynamicShortcut(owner.context, owner.BuildBabyMonitorShortcut());

        public PinnedShortcutSnapshot? ReadPinnedBabyMonitor() =>
            owner.PinnedShortcuts()
                .Where(shortcut => shortcut.Id == BabyMonitorShortcuts.ReservedId)
                .Select(shortcut => new PinnedShortcutSnapshot(shortcut.Id!, shortcut.ShortLabel, shortcut.IsEnabled))
                .FirstOrDefault();

        public void RefreshPinnedBabyMonitor() =>
            ShortcutManagerCompat.UpdateShortcuts(owner.context, [owner.BuildBabyMonitorShortcut()]);

        public void EnablePinnedBabyMonitor()
        {
            var copies = owner.PinnedShortcuts().Where(shortcut => shortcut.Id == BabyMonitorShortcuts.ReservedId).ToList();
            if (copies.Count > 0)
            {
                ShortcutManagerCompat.EnableShortcuts(owner.context, copies);
            }
        }

        public void DisablePinnedBabyMonitor() =>
            ShortcutManagerCompat.DisableShortcuts(
                owner.context, [BabyMonitorShortcuts.ReservedId], SessionSurfaceCoordinator.SignedOutMessage);
    }

    private ShortcutInfoCompat NeutralPinnedShortcut(string id, string message)
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction(Intent.ActionView);

        intent.AddFlags(ActivityFlags.SingleTop);

        return new ShortcutInfoCompat.Builder(context, id)!
            .SetShortLabel(message)!
            .SetLongLabel(message)!
            .SetIntent(intent)!
            .Build()!;
    }

    private List<ShortcutInfoCompat> DynamicShortcuts() =>
        NonNull(ShortcutManagerCompat.GetDynamicShortcuts(context));

    private List<ShortcutInfoCompat> PinnedShortcuts() =>
        NonNull(ShortcutManagerCompat.GetShortcuts(context, ShortcutManagerCompat.FlagMatchPinned));

    private static List<ShortcutInfoCompat> NonNull(IList<ShortcutInfoCompat>? shortcuts) =>
        (shortcuts ?? Array.Empty<ShortcutInfoCompat>())
            .Where(shortcut => shortcut is not null)
            .Select(shortcut => shortcut!)
            .ToList();

    internal static IReadOnlyList<ShortcutEntry> MapToEntries(DynamicShortcutPlan plan) =>
        (plan?.Entries ?? Array.Empty<DynamicShortcutEntry>())
            .OrderBy(entry => entry.RankIndex)
            .Select(entry => new ShortcutEntry(
                entry.DeviceId,
                entry.ChannelIndex,
                entry.ShortLabel,
                entry.LongLabel,
                entry.RankIndex))
            .ToArray();

    private void OnFavouritesChanged(object? sender, EventArgs e) => _ = RequestRepublishAsync();

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref sessionEpoch);

        if (sessionService?.IsAuthenticated == true)
        {
            _ = RequestRepublishAsync();
        }
    }

    private int CurrentEpoch() => Volatile.Read(ref sessionEpoch);

    private bool SessionStillCurrent(int epoch) => epoch == CurrentEpoch() && sessionService is not { IsAuthenticated: false };

    private async Task<DynamicShortcutPlan> BuildPlanAsync(CancellationToken ct)
    {
        if (favouritesService is null || apiClient is null)
        {
            log("ReeveShortcutPublisher: cannot build a shortcut plan — favourites or API client unavailable.");
            return DynamicShortcutPlan.Empty;
        }

        if (sessionService is { IsAuthenticated: false })
        {
            return DynamicShortcutPlan.Empty;
        }

        var epoch = CurrentEpoch();

        planEpoch = epoch;

        var favourites = await favouritesService.GetAsync(ct).ConfigureAwait(false);
        var devices = await apiClient.GetDevicesAsync(ct).ConfigureAwait(false);
        var candidates = devices.SelectMany(ToCandidates).ToArray();

        RestoreOutstandingPinnedCopies(candidates, epoch);

        return DynamicShortcutPlan.Create(favourites, candidates, MaxShortcutCount());
    }

    private void RestoreOutstandingPinnedCopies(IReadOnlyList<ShortcutCandidateDevice> candidates, int epoch)
    {
        if (!pinnedRestoreOutstanding)
        {
            return;
        }

        if (epoch != CurrentEpoch() || sessionService is { IsAuthenticated: false })
        {
            log(
                "ReeveShortcutPublisher: the deferred pinned restore was refused — the session changed while the " +
                "device list was on the wire. The repair stays owed.");
            return;
        }

        try
        {
            var result = PinnedShortcutScrub.Enable(
                new PlatformPinnedShortcutSurface(this),
                SessionSurfaceCoordinator.SignedOutMessage,
                candidates
                    .Select(candidate => new ShortcutEntry(
                        candidate.DeviceId,
                        candidate.ChannelIndex,
                        candidate.FriendlyName,
                        candidate.FriendlyName,
                        0))
                    .ToArray(),
                log,
                babyMonitorOffered);

            pinnedRestoreOutstanding = result.RestoreOutstanding;
        }
        catch (Exception ex)
        {
            log($"ReeveShortcutPublisher: the deferred pinned restore failed — {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static IEnumerable<ShortcutCandidateDevice> ToCandidates(TypedDeviceSummaryResponse device)
    {
        if (DeviceControlGangs.IsChannelDeviceType(device.DeviceType))
        {
            return DeviceControlGangs
                .Resolve(
                    device.Id,
                    device.DeviceType,
                    device.FriendlyName,
                    device.RoomName,
                    device.AvailabilityDescriptor,
                    device.CanonicalState)
                .Select(gang => new ShortcutCandidateDevice(device.Id, gang.Title, gang.Index))
                .ToArray();
        }

        return [new ShortcutCandidateDevice(device.Id, device.FriendlyName)];
    }

    private Task ApplyPlanAsync(DynamicShortcutPlan plan, CancellationToken ct)
    {
        if (plan is null)
        {
            return Task.CompletedTask;
        }

        var epoch = planEpoch;

        return ApplyAsync();

        async Task ApplyAsync()
        {
            if (plan.RemoveAll)
            {
                await RemoveAllAsync().ConfigureAwait(false);
            }

            if (plan.DisablePinned)
            {
                try
                {
                    await DisablePinnedAsync(plan.DisabledMessage ?? SessionSurfaceCoordinator.SignedOutMessage)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    log($"ReeveShortcutPublisher: the pinned scrub in this plan failed — {ex.Message}");
                }
            }

            await PublishUnderEpochAsync(MapToEntries(plan), epoch).ConfigureAwait(false);
        }
    }

    private int? MaxShortcutCount()
    {
        try
        {
            return ShortcutManagerCompat.GetMaxShortcutCountPerActivity(context);
        }
        catch (Exception ex)
        {
            log($"ReeveShortcutPublisher: max shortcut count unavailable — {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private bool IsRateLimited()
    {
        try
        {
            return ShortcutManagerCompat.IsRateLimitingActive(context);
        }
        catch (Exception ex)
        {
            log($"ReeveShortcutPublisher: rate-limit probe failed — {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private ShortcutInfoCompat BuildBabyMonitorShortcut()
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction(Intent.ActionView);
        intent.AddFlags(ActivityFlags.SingleTop);
        intent.PutExtra(DeviceDeepLinkKeys.BabyMonitorTarget, "open");
        return new ShortcutInfoCompat.Builder(context, BabyMonitorShortcuts.ReservedId)!
            .SetShortLabel(BabyMonitorShortcuts.Label)!
            .SetLongLabel(BabyMonitorShortcuts.Label)!
            .SetIntent(intent)!
            .Build()!;
    }

    private ShortcutInfoCompat BuildShortcut(ShortcutEntry entry)
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetAction(Intent.ActionView);
        intent.AddFlags(ActivityFlags.SingleTop);
        intent.PutExtra(DeviceDeepLinkKeys.DeviceId, entry.DeviceId.ToString());
        if (entry.ChannelIndex is int index)
        {
            intent.PutExtra(DeviceDeepLinkKeys.ChannelIndex, index);
        }

        var longLabel = string.IsNullOrWhiteSpace(entry.LongLabel) ? entry.ShortLabel : entry.LongLabel;

        return new ShortcutInfoCompat.Builder(context, DynamicShortcutLauncher.ShortcutIdFor(entry))!
            .SetShortLabel(entry.ShortLabel)!
            .SetLongLabel(longLabel)!
            .SetRank(entry.RankIndex)!
            .SetIntent(intent)!
            .Build()!;
    }

    private Task RunOffThreadAsync(Action work) => Task.Run(() =>
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            log($"ReeveShortcutPublisher: shortcut update failed — {ex.GetType().Name}: {ex.Message}");
        }
    });

    private Task RunOffThreadStrictAsync(Action work) => Task.Run(() =>
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            log($"ReeveShortcutPublisher: shortcut update failed — {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    });

    private T? Resolve<T>()
        where T : class
    {
        try
        {
            return ServiceProviderAccessor.Services?.GetService<T>();
        }
        catch (Exception ex)
        {
            log($"ReeveShortcutPublisher: could not resolve {typeof(T).Name} — {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (favouritesChangeSignal is not null)
        {
            favouritesChangeSignal.Changed -= OnFavouritesChanged;
        }

        if (sessionService is not null)
        {
            sessionService.SessionChanged -= OnSessionChanged;
        }
    }
}
