using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.Android;

public enum TileState
{
    Unavailable,

    Inactive,

    Active,
}

public enum SceneSlotArmOutcome
{
    Armed,

    Refused,

    Superseded,
}

public sealed record SceneSlotState(int Slot, string Label, TileState TileState, bool IsArmed);

public sealed class SceneSlotArmChangedEventArgs(int slot, bool isArmed) : EventArgs
{
    public int Slot { get; } = slot;

    public bool IsArmed { get; } = isArmed;
}

public sealed class QuickSettingsSceneSlots : IDisposable
{
    public const int SlotCount = 3;

    public static readonly IReadOnlyList<int> SlotNumbers = [1, 2, 3];

    public static readonly TimeSpan DefaultConfirmWindow = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan SessionRehydrationTimeout = TimeSpan.FromSeconds(8);

    public const string SignedOutLabel = "Sign in to Reeve";

    public const string UnconfiguredLabel = "Choose a scene in Reeve";

    public const string QuickSettingsDisabledLabel = "Quick Settings off in Reeve";

    public const string ConfirmLabel = "Confirm?";

    private readonly ISettingsService _settings;
    private readonly ISessionService _session;
    private readonly IReeveApiClient _api;
    private readonly IMainThreadDispatcher? _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _confirmWindow;
    private readonly TimeSpan _sessionRehydrationTimeout;
    private readonly Action<string> _log;

    private readonly object _epochGate = new();

    private ArmedSlot? _arm;

    private long _generation;

    private ITimer? _expiryTimer;
    private volatile bool _disposed;

    public QuickSettingsSceneSlots(
        ISettingsService settings,
        ISessionService session,
        IReeveApiClient api,
        IMainThreadDispatcher? mainThreadDispatcher = null,
        TimeProvider? timeProvider = null,
        TimeSpan? confirmWindow = null,
        TimeSpan? sessionRehydrationTimeout = null,
        Action<string>? log = null)
    {
        _settings = settings;
        _session = session;
        _api = api;
        _dispatcher = mainThreadDispatcher;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _confirmWindow = confirmWindow ?? DefaultConfirmWindow;
        _sessionRehydrationTimeout = sessionRehydrationTimeout ?? SessionRehydrationTimeout;
        _log = log ?? (message => System.Diagnostics.Debug.WriteLine(message));
    }

    public event EventHandler<SceneSlotArmChangedEventArgs>? ArmStateChanged;

    public event Action<string>? WriteOutcomeNotice;
    public event Action<IReadOnlyList<SceneSlotState>>? SlotStatesRefreshed;

    public TimeSpan ConfirmWindow => _confirmWindow;

    public bool IsArmed(int slot)
    {
        ValidateSlot(slot);
        return CurrentArm()?.Slot == slot;
    }

    public async Task<IReadOnlyList<SceneSlotState>> GetSlotStatesAsync(CancellationToken cancellationToken = default)
    {
        if (!await EnsureSessionResolvedAsync(cancellationToken).ConfigureAwait(false))
        {
            return AllSlots(SignedOutLabel, TileState.Inactive);
        }

        if (!await _settings.GetShowInQuickSettingsEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            return AllSlots(QuickSettingsDisabledLabel, TileState.Inactive);
        }

        if (!await MappingBelongsToCurrentPrincipalAsync(cancellationToken).ConfigureAwait(false))
        {
            return AllSlots(UnconfiguredLabel, TileState.Inactive);
        }

        if (!MobilePermissions.MayOfferScenes(_session.CurrentUser))
        {
            return AllSlots(UnconfiguredLabel, TileState.Inactive);
        }

        var mapped = new Guid?[SlotCount];
        for (var i = 0; i < SlotCount; i++)
        {
            mapped[i] = await _settings.GetSceneSlotAsync(SlotNumbers[i], cancellationToken).ConfigureAwait(false);
        }

        var names = new Dictionary<Guid, string>();
        if (Array.Exists(mapped, m => m is not null))
        {
            foreach (var scene in await _api.GetScenesAsync(cancellationToken).ConfigureAwait(false))
            {
                names[scene.Id] = scene.Name;
            }
        }

        var states = new SceneSlotState[SlotCount];
        var arm = CurrentArm();
        for (var i = 0; i < SlotCount; i++)
        {
            var slot = SlotNumbers[i];

            if (arm?.Slot == slot)
            {
                states[i] = new SceneSlotState(slot, ConfirmLabel, TileState.Active, IsArmed: true);
            }
            else if (mapped[i] is { } sceneId && names.TryGetValue(sceneId, out var name))
            {
                states[i] = new SceneSlotState(slot, name, TileState.Inactive, IsArmed: false);
            }
            else
            {
                states[i] = new SceneSlotState(slot, UnconfiguredLabel, TileState.Inactive, IsArmed: false);
            }
        }

        return states;
    }

    public async Task<SceneSlotArmOutcome> ArmAsync(int slot, CancellationToken cancellationToken = default)
    {
        ValidateSlot(slot);

        long entryGeneration;
        lock (_epochGate)
        {
            entryGeneration = _generation;
        }

        if (!await EnsureSessionResolvedAsync(cancellationToken).ConfigureAwait(false))
        {
            return SceneSlotArmOutcome.Refused;
        }

        if (!await _settings.GetShowInQuickSettingsEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            return SceneSlotArmOutcome.Refused;
        }

        if (!await MappingBelongsToCurrentPrincipalAsync(cancellationToken).ConfigureAwait(false))
        {
            return SceneSlotArmOutcome.Refused;
        }

        if (await _settings.GetSceneSlotAsync(slot, cancellationToken).ConfigureAwait(false) is not { } sceneId)
        {
            return SceneSlotArmOutcome.Refused;
        }

        if (!await IsRunnableAsync(sceneId, cancellationToken).ConfigureAwait(false))
        {
            return SceneSlotArmOutcome.Refused;
        }

        long generation;
        lock (_epochGate)
        {
            if (_generation != entryGeneration)
            {
                return SceneSlotArmOutcome.Superseded;
            }

            generation = ++_generation;
            CancelExpiryTimer();
        }

        Post(() =>
        {
            ArmedSlot? previous;
            lock (_epochGate)
            {
                if (_generation != generation)
                {
                    return;
                }

                previous = _arm;
                _arm = new ArmedSlot(slot, sceneId, generation);
            }

            if (previous is not null && previous.Slot != slot)
            {
                RaiseArmChanged(previous.Slot, isArmed: false);
            }

            RaiseArmChanged(slot, isArmed: true);
        });

        lock (_epochGate)
        {
            if (_generation != generation)
            {
                return SceneSlotArmOutcome.Superseded;
            }

            _expiryTimer = _timeProvider.CreateTimer(
                _ => OnWindowLapsed(generation), state: null, _confirmWindow, Timeout.InfiniteTimeSpan);
        }

        return SceneSlotArmOutcome.Armed;
    }

    public Func<CancellationToken, Task<SceneActivationResult>>? Confirm(int slot)
    {
        ValidateSlot(slot);

        ArmedSlot arm;
        lock (_epochGate)
        {
            if (_arm is not { } live || live.Slot != slot || live.Generation != _generation)
            {
                return null;
            }

            arm = live;

            _generation++;
            CancelExpiryTimer();
        }

        Post(() =>
        {
            lock (_epochGate)
            {
                if (_arm?.Generation == arm.Generation)
                {
                    _arm = null;
                }
            }

            RaiseArmChanged(slot, isArmed: false);
        });

        var api = _api;
        var sceneId = arm.SceneId;
        Task<SceneActivationResult>? started = null;
        var gate = new object();
        return cancellationToken =>
        {
            lock (gate)
            {
                started ??= ActivateAsync();
                return started;
            }

            async Task<SceneActivationResult> ActivateAsync()
            {
                try { return await api.ActivateSceneAsync(sceneId, cancellationToken).ConfigureAwait(false); }
                catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
                {
                    await WriteOutcomeHandler.TryHandleAsync(exception, message => WriteOutcomeNotice?.Invoke(message), async () =>
                    {
                        var states = await GetSlotStatesAsync(cancellationToken).ConfigureAwait(false);
                        SlotStatesRefreshed?.Invoke(states);
                    }).ConfigureAwait(false);
                    throw;
                }
            }
        };
    }

    public void DisarmAll()
    {
        lock (_epochGate)
        {
            _generation++;
            CancelExpiryTimer();
        }

        Post(() =>
        {
            ArmedSlot? arm;
            lock (_epochGate)
            {
                arm = _arm;
                if (arm is null)
                {
                    return;
                }

                _arm = null;
            }

            RaiseArmChanged(arm.Slot, isArmed: false);
        });
    }

    public async Task<bool> EnsureSlotOwnerAsync(Guid? userId, CancellationToken cancellationToken = default)
    {
        if (userId is null)
        {
            _log("QuickSettingsSceneSlots: the signed-in principal is unreadable, so the slot mapping is left "
                + "exactly as it is — the next sign-in that can read an identity still makes the ownership check.");
            return false;
        }

        var owner = await _settings.GetSceneSlotOwnerAsync(cancellationToken).ConfigureAwait(false);
        if (owner == userId)
        {
            return false;
        }

        if (owner is null && !await AnySlotMappedAsync(cancellationToken).ConfigureAwait(false))
        {
            await _settings.SetSceneSlotOwnerAsync(userId, cancellationToken).ConfigureAwait(false);
            return false;
        }

        await ClearSlotsAsync(cancellationToken).ConfigureAwait(false);
        await _settings.SetSceneSlotOwnerAsync(userId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> MappingBelongsToCurrentPrincipalAsync(CancellationToken cancellationToken)
    {
        if (await _settings.GetSceneSlotOwnerAsync(cancellationToken).ConfigureAwait(false) is not { } owner)
        {
            return true;
        }

        var principal = _session.CurrentUser?.Id;
        if (owner == principal)
        {
            return true;
        }

        _log("QuickSettingsSceneSlots: the persisted slot mapping belongs to another principal (or the signed-in "
            + "one cannot be read), so the tiles project as unconfigured and refuse to arm until the sign-in "
            + "ownership check has unmapped them.");
        return false;
    }

    private async Task<bool> AnySlotMappedAsync(CancellationToken cancellationToken)
    {
        foreach (var slot in SlotNumbers)
        {
            if (await _settings.GetSceneSlotAsync(slot, cancellationToken).ConfigureAwait(false) is not null)
            {
                return true;
            }
        }

        return false;
    }

    public async Task ClearSlotsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            DisarmAll();
        }
        catch (Exception ex)
        {
            _log($"QuickSettingsSceneSlots: the sign-out disarm threw ({ex.GetType().Name}: {ex.Message}) — "
                + "continuing to the persisted slot unmap, which is the half that survives process death.");
        }

        await _settings.ClearSceneSlotsAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_epochGate)
        {
            _generation++;
            CancelExpiryTimer();

            _arm = null;
        }
    }

    private void OnWindowLapsed(long generation)
    {
        lock (_epochGate)
        {
            if (_generation != generation)
            {
                return;
            }

            _generation++;
            CancelExpiryTimer();
        }

        Post(() =>
        {
            ArmedSlot? arm;
            lock (_epochGate)
            {
                arm = _arm;
                if (arm is null || arm.Generation != generation)
                {
                    return;
                }

                _arm = null;
            }

            RaiseArmChanged(arm.Slot, isArmed: false);
        });
    }

    private async Task<bool> EnsureSessionResolvedAsync(CancellationToken cancellationToken)
    {
        if (_session.IsAuthenticated)
        {
            return true;
        }

        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(_sessionRehydrationTimeout);
            await _session.InitializeAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log($"QuickSettingsSceneSlots: session rehydration failed ({ex.GetType().Name}: {ex.Message}) — "
                + "falling through to the signed-out tile, which is the honest answer when the cookie cannot be read "
                + $"or cannot be read inside the {_sessionRehydrationTimeout.TotalSeconds:0.###}s tile budget.");
        }

        return _session.IsAuthenticated;
    }

    private async Task<bool> IsRunnableAsync(Guid sceneId, CancellationToken cancellationToken)
    {
        if (!MobilePermissions.MayOfferScenes(_session.CurrentUser))
        {
            return false;
        }

        try
        {
            foreach (var scene in await _api.GetScenesAsync(cancellationToken).ConfigureAwait(false))
            {
                if (scene.Id == sceneId)
                {
                    return true;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log($"QuickSettingsSceneSlots: the runnable scene list could not be read ({ex.GetType().Name}: "
                + $"{ex.Message}) — refusing the arm rather than confirming a scene id nothing could verify.");
        }

        return false;
    }

    private ArmedSlot? CurrentArm()
    {
        lock (_epochGate)
        {
            return _arm;
        }
    }

    private void RaiseArmChanged(int slot, bool isArmed) =>
        ArmStateChanged?.Invoke(this, new SceneSlotArmChangedEventArgs(slot, isArmed));

    private void Post(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (_dispatcher is null)
        {
            action();
            return;
        }

        _dispatcher.Post(action);
    }

    private void CancelExpiryTimer()
    {
        _expiryTimer?.Dispose();
        _expiryTimer = null;
    }

    private static SceneSlotState[] AllSlots(string label, TileState state) =>
        [.. SlotNumbers.Select(slot => new SceneSlotState(slot, label, state, IsArmed: false))];

    private static void ValidateSlot(int slot)
    {
        if (slot < 1 || slot > SlotCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(slot), slot, $"Quick Settings scene slots are 1-based and there are exactly {SlotCount} of them.");
        }
    }

    private sealed record ArmedSlot(int Slot, Guid SceneId, long Generation);
}
