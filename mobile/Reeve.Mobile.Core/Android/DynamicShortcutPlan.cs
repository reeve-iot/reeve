using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.Android;

public sealed record ShortcutCandidateDevice(Guid DeviceId, string FriendlyName, int? ChannelIndex = null);

public sealed record DynamicShortcutEntry(
    Guid DeviceId,
    int? ChannelIndex,
    string ShortLabel,
    string LongLabel,
    int RankIndex)
{
    public string TargetId => ChannelIndex is int index
        ? DeviceControlGangs.FormatControlId(DeviceId, index)
        : DeviceId.ToString();
}

public sealed record DynamicShortcutPlan(
    IReadOnlyList<DynamicShortcutEntry> Entries,
    bool RemoveAll,
    bool DisablePinned,
    string? DisabledMessage)
{
    public const int MaxDynamicShortcuts = 4;

    public const string SignedOutDisabledMessage = "Sign in to Reeve";

    public static DynamicShortcutPlan Empty { get; } = new([], RemoveAll: false, DisablePinned: false, DisabledMessage: null);

    public static DynamicShortcutPlan SignedOut() =>
        new([], RemoveAll: true, DisablePinned: true, DisabledMessage: SignedOutDisabledMessage);

    public static DynamicShortcutPlan Create(
        IReadOnlyList<Guid>? favourites,
        IReadOnlyList<ShortcutCandidateDevice>? accessibleDevices,
        int? platformMaxShortcutCount = null)
    {
        var cap = ResolveCap(platformMaxShortcutCount);
        if (cap <= 0 || favourites is not { Count: > 0 } || accessibleDevices is not { Count: > 0 })
        {
            return Empty;
        }

        var candidates = IndexCandidates(accessibleDevices);

        var entries = SelectEntries(favourites, candidates, cap);

        return entries.Count == 0
            ? Empty
            : new DynamicShortcutPlan(entries, RemoveAll: false, DisablePinned: false, DisabledMessage: null);
    }

    private static Dictionary<Guid, List<ShortcutCandidateDevice>> IndexCandidates(IReadOnlyList<ShortcutCandidateDevice> accessibleDevices)
    {
        var candidates = new Dictionary<Guid, List<ShortcutCandidateDevice>>();
        var seenTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in accessibleDevices)
        {
            if (string.IsNullOrWhiteSpace(candidate.FriendlyName))
            {
                continue;
            }

            var target = candidate.ChannelIndex is int index
                ? DeviceControlGangs.FormatControlId(candidate.DeviceId, index)
                : candidate.DeviceId.ToString();
            if (!seenTargets.Add(target))
            {
                continue;
            }

            if (!candidates.TryGetValue(candidate.DeviceId, out var forDevice))
            {
                forDevice = [];
                candidates[candidate.DeviceId] = forDevice;
            }

            forDevice.Add(candidate);
        }

        return candidates;
    }

    private static List<DynamicShortcutEntry> SelectEntries(
        IReadOnlyList<Guid> favourites,
        Dictionary<Guid, List<ShortcutCandidateDevice>> candidates,
        int cap)
    {
        var entries = new List<DynamicShortcutEntry>(cap);
        var usedDevices = new HashSet<Guid>();
        foreach (var favourite in favourites)
        {
            if (entries.Count >= cap)
            {
                break;
            }

            if (!usedDevices.Add(favourite) || !candidates.TryGetValue(favourite, out var forDevice))
            {
                continue;
            }

            foreach (var candidate in forDevice)
            {
                if (entries.Count >= cap)
                {
                    break;
                }

                entries.Add(new DynamicShortcutEntry(
                    candidate.DeviceId,
                    candidate.ChannelIndex,
                    candidate.FriendlyName,
                    candidate.FriendlyName,
                    entries.Count));
            }
        }

        return entries;
    }

    private static int ResolveCap(int? platformMaxShortcutCount) =>
        platformMaxShortcutCount is int platform
            ? Math.Max(0, Math.Min(MaxDynamicShortcuts, platform))
            : MaxDynamicShortcuts;
}

public sealed class DynamicShortcutCoalescer
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMilliseconds(750);

    private readonly Func<CancellationToken, Task<DynamicShortcutPlan>> _buildAsync;
    private readonly Func<DynamicShortcutPlan, CancellationToken, Task> _pushAsync;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly TimeSpan _window;
    private readonly object _sync = new();

    private long _requested;
    private long _pushed;
    private bool _running;
    private Task _inFlight = Task.CompletedTask;

    public DynamicShortcutCoalescer(
        Func<CancellationToken, Task<DynamicShortcutPlan>> buildAsync,
        Func<DynamicShortcutPlan, CancellationToken, Task> pushAsync,
        TimeSpan? window = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _buildAsync = buildAsync ?? throw new ArgumentNullException(nameof(buildAsync));
        _pushAsync = pushAsync ?? throw new ArgumentNullException(nameof(pushAsync));
        _window = window ?? DefaultWindow;
        _delayAsync = delayAsync ?? Task.Delay;
    }

    public Task RequestAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            _requested++;
            if (!_running)
            {
                _running = true;
                _inFlight = RunAsync(ct);
            }

            return _inFlight;
        }
    }

    public Task PushNowAsync(DynamicShortcutPlan plan, CancellationToken ct = default)
    {
        lock (_sync)
        {
            _pushed = _requested;
        }

        return _pushAsync(plan, ct);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        await Task.Yield();

        var released = false;
        try
        {
            while (true)
            {
                long seen;
                lock (_sync)
                {
                    seen = _requested;
                }

                await _delayAsync(_window, ct).ConfigureAwait(false);

                bool push;
                lock (_sync)
                {
                    if (_requested != seen)
                    {
                        continue;
                    }

                    push = _pushed < seen;
                    _pushed = seen;
                }

                if (push)
                {
                    var plan = await _buildAsync(ct).ConfigureAwait(false);
                    await _pushAsync(plan, ct).ConfigureAwait(false);
                }

                lock (_sync)
                {
                    if (_requested == seen)
                    {
                        _running = false;
                        released = true;
                        return;
                    }
                }
            }
        }
        finally
        {
            if (!released)
            {
                lock (_sync)
                {
                    _running = false;
                }
            }
        }
    }
}
