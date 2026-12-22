using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Core.ViewModels.BabyMonitor;

public sealed partial class BabyMonitorProfileRow(
    BabyMonitorMyProfileResponse profile, IAsyncRelayCommand toggleCommand, TimeProvider timeProvider, TimeZoneInfo zone) : ObservableObject
{
    private bool loadingStill;
    private bool stillWanted;

    public BabyMonitorMyProfileResponse Profile { get; } = profile;

    public string Name => Profile.Name;

    public string CameraName => Profile.CameraName;

    public IAsyncRelayCommand ToggleCommand { get; } = toggleCommand;

    public IAsyncRelayCommand? ShowPictureCommand { get; init; }

    public bool AutoPreview { get; set; }

    public bool PictureRequested { get; private set; }

    public void RequestPicture()
    {
        PictureRequested = true;
    }

    public void ReleasePicture()
    {
        PictureRequested = false;
        StillBytes = null;
        StillFetchedAt = null;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning))]
    [NotifyPropertyChangedFor(nameof(ToggleLabel))]
    [NotifyPropertyChangedFor(nameof(ActionLabel))]
    [NotifyPropertyChangedFor(nameof(ShowStill))]
    [NotifyPropertyChangedFor(nameof(ShowStillPlaceholder))]
    [NotifyPropertyChangedFor(nameof(CanShowPicture))]
    public partial RoomState State { get; set; } = RoomState.Idle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionLabel))]
    public partial bool IsOnlyRoom { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStill))]
    [NotifyPropertyChangedFor(nameof(ShowStill))]
    [NotifyPropertyChangedFor(nameof(ShowStillPlaceholder))]
    public partial byte[]? StillBytes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StillCaption))]
    public partial DateTimeOffset? StillFetchedAt { get; set; }

    public bool IsRunning => BabyMonitorRoomStates.IsLive(State);

    public string ToggleLabel => IsRunning ? "Stop" : "Start";

    public string ActionLabel => IsOnlyRoom ? (IsRunning ? "Stop watching" : "Start watching") : ToggleLabel;

    public bool HasStill => StillBytes is not null;

    public string StillCaption => StillFetchedAt is { } at
        ? $"Last picture {TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)}"
        : string.Empty;

    public bool ShowStill => !IsRunning && HasStill;

    public bool CanShowPicture => BabyMonitorRoomStates.FetchesStill(State);

    public bool ShowStillPlaceholder => !IsRunning && !HasStill;

    public async Task LoadStillAsync(IRoomStillSource source)
    {
        if (loadingStill)
        {
            stillWanted = true;
            return;
        }

        loadingStill = true;
        try
        {
            do
            {
                stillWanted = false;
                if (!BabyMonitorRoomStates.FetchesStill(State) || !(AutoPreview || PictureRequested))
                {
                    break;
                }

                try
                {
                    var bytes = await source.GetAsync(Profile.CameraDeviceId, CancellationToken.None).ConfigureAwait(true);

                    if (!(AutoPreview || PictureRequested))
                    {
                        break;
                    }

                    StillBytes = bytes;
                    StillFetchedAt = bytes is null ? null : timeProvider.GetUtcNow();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    StillBytes = null;
                    StillFetchedAt = null;
                }
            }
            while (stillWanted);
        }
        finally
        {
            loadingStill = false;
        }
    }
}

public sealed partial class BabyMonitorViewModel : ObservableObject
{
    public const string TurnedOffMessage = "Turned off by the operator";
    public const string TooManyMessage = "Up to four rooms at once";
    public const string StartLabel = "Start last rooms";
    public const string StripNote = "A detected cry or movement rings. Problems are quiet notifications; one that lasts 5 minutes also chimes once, unless you turn that off.";

    private readonly IBabyMonitorApiClient api;
    private readonly IBabyMonitorSessions sessions;
    private readonly IBabyMonitorLocalStore store;
    private readonly IAppVisibility visibility;
    private readonly IAppNavigator navigator;
    private readonly IReeveApiClient devices;
    private readonly ISessionManager sessionManager;
    private readonly IMainThreadDispatcher dispatcher;
    private readonly TimeProvider timeProvider;
    private readonly IAlarmReadiness readiness;
    private readonly IRoomStillSource stills;
    private readonly ISettingsService settings;
    private bool autoPreview;
    private readonly TimeZoneInfo zone;
    private IReadOnlyList<BabyMonitorMyProfileResponse> mine = [];
    private bool pageShown;
    private bool attached;
    private bool firstStartHandled;

    public BabyMonitorViewModel(
        IBabyMonitorApiClient api,
        IBabyMonitorSessions sessions,
        IBabyMonitorLocalStore store,
        IAppVisibility visibility,
        IAppNavigator navigator,
        IReeveApiClient devices,
        ISessionManager sessionManager,
        IMainThreadDispatcher dispatcher,
        TimeProvider timeProvider,
        IAlarmReadiness readiness,
        IRoomStillSource stills,
        ISettingsService settings,
        TimeZoneInfo? localZone = null)
    {
        this.settings = settings;
        this.api = api;
        this.sessions = sessions;
        this.store = store;
        this.visibility = visibility;
        this.navigator = navigator;
        this.devices = devices;
        this.sessionManager = sessionManager;
        this.dispatcher = dispatcher;
        this.timeProvider = timeProvider;
        this.readiness = readiness;
        this.stills = stills;
        zone = localZone ?? TimeZoneInfo.Local;
    }

    public ObservableCollection<BabyMonitorProfileRow> Profiles { get; } = [];

    public ObservableCollection<BabyMonitorTileViewModel> Tiles { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAvailable))]
    [NotifyPropertyChangedFor(nameof(ShowStart))]
    public partial bool IsDisabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMessage))]
    public partial string? Message { get; set; }

    private ReadinessLight? collapsedStripSeverity;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStopAll))]
    public partial bool AnyRunning { get; set; }

    [ObservableProperty]
    public partial RoomState WorstRoom { get; set; } = RoomState.Idle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StripProblem))]
    [NotifyPropertyChangedFor(nameof(StripProblemShown))]
    [NotifyPropertyChangedFor(nameof(ShowFullScreenAttention))]
    [NotifyPropertyChangedFor(nameof(FullScreenSeverity))]
    public partial ReadinessLight ServerLight { get; set; } = ReadinessLight.Green;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StripProblem))]
    [NotifyPropertyChangedFor(nameof(StripProblemShown))]
    [NotifyPropertyChangedFor(nameof(ShowFullScreenAttention))]
    public partial string ServerText { get; set; } = "Server: connected";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StripProblem))]
    [NotifyPropertyChangedFor(nameof(StripProblemShown))]
    [NotifyPropertyChangedFor(nameof(ShowFullScreenAttention))]
    [NotifyPropertyChangedFor(nameof(FullScreenSeverity))]
    public partial ReadinessLight EvaluatorLight { get; set; } = ReadinessLight.Green;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StripProblem))]
    [NotifyPropertyChangedFor(nameof(StripProblemShown))]
    [NotifyPropertyChangedFor(nameof(ShowFullScreenAttention))]
    public partial string EvaluatorText { get; set; } = "Watching: ok";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StripProblem))]
    [NotifyPropertyChangedFor(nameof(StripProblemShown))]
    [NotifyPropertyChangedFor(nameof(ShowFullScreenAttention))]
    [NotifyPropertyChangedFor(nameof(FullScreenSeverity))]
    public partial ReadinessLight ReadinessLight { get; set; } = ReadinessLight.Info;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StripProblem))]
    [NotifyPropertyChangedFor(nameof(StripProblemShown))]
    [NotifyPropertyChangedFor(nameof(ShowFullScreenAttention))]
    public partial string ReadinessText { get; set; } = "Alarm readiness: checking";
    public ObservableCollection<BabyMonitorTileViewModel> Attention { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFullScreen))]
    [NotifyPropertyChangedFor(nameof(IsNotFullScreen))]
    [NotifyPropertyChangedFor(nameof(ShowFullScreenAttention))]
    [NotifyPropertyChangedFor(nameof(ShowMessage))]
    public partial BabyMonitorTileViewModel? FullScreenTile { get; set; }

    public bool IsAvailable => !IsDisabled;

    public const string NoRoomsMessage = "No rooms are set up for you yet";

    private bool profilesLoaded;
    private bool loadFailed;

    public bool HasManyProfiles => Profiles.Count > 1;

    public bool ShowStart => HasManyProfiles && IsAvailable;

    public bool ShowStopAll => AnyRunning;

    public bool ShowNoRooms => profilesLoaded && IsAvailable && Profiles.Count == 0;

    private BabyMonitorStatus Status => BabyMonitorRoomStates.Status(WorstRoom, AnyRunning, ServerLight, EvaluatorLight, ReadinessLight);

    public ReadinessLight StatusLight => Status.Light;

    public string StatusHeadline => Status.Headline;

    public bool IsFullScreen => FullScreenTile is not null;

    public bool IsNotFullScreen => FullScreenTile is null;

    public bool ShowMessage => !IsFullScreen && !string.IsNullOrWhiteSpace(Message);

    public string? StripProblem
    {
        get
        {
            var lines = new List<string>();
            AddIfWrong(lines, ServerLight, ServerText);
            AddIfWrong(lines, EvaluatorLight, EvaluatorText);
            AddIfWrong(lines, ReadinessLight, ReadinessText);
            return lines.Count == 0 ? null : string.Join('\n', lines);
        }
    }

    private ReadinessLight? StripSeverity
    {
        get
        {
            ReadinessLight[] lights = [ServerLight, EvaluatorLight, ReadinessLight];
            return lights.Contains(ReadinessLight.Red) ? ReadinessLight.Red
                : lights.Contains(ReadinessLight.Amber) ? ReadinessLight.Amber
                : null;
        }
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(ServerLight) or nameof(EvaluatorLight) or nameof(ReadinessLight) or nameof(AnyRunning) or nameof(WorstRoom))
        {
            OnPropertyChanged(nameof(StatusLight));
            OnPropertyChanged(nameof(StatusHeadline));
        }

        if (collapsedStripSeverity is not null
            && e.PropertyName is nameof(ServerLight) or nameof(EvaluatorLight) or nameof(ReadinessLight)
            && collapsedStripSeverity != StripSeverity)
        {
            collapsedStripSeverity = null;
            RaiseOverlayChanged();
        }
    }

    private void RaiseOverlayChanged()
    {
        OnPropertyChanged(nameof(StripProblemShown));
        OnPropertyChanged(nameof(ShowFullScreenAttention));
        OnPropertyChanged(nameof(FullScreenSeverity));
    }

    public ReadinessLight FullScreenSeverity
        => Attention.Count > 0 || ServerLight == ReadinessLight.Red || EvaluatorLight == ReadinessLight.Red
            || ReadinessLight == ReadinessLight.Red
            ? ReadinessLight.Red
            : ReadinessLight.Amber;

    public bool ShowFullScreenAttention => IsFullScreen && (Attention.Count > 0 || StripProblemShown);

    public bool StripProblemShown => StripProblem is not null && collapsedStripSeverity != StripSeverity;

    [RelayCommand]
    public void CollapseStripProblem()
    {
        collapsedStripSeverity = StripSeverity;
        RaiseOverlayChanged();
    }

    public bool PictureActive => visibility.IsVisible && pageShown;

    public async Task AppearingAsync()
    {
        SetPageShown(true);
        await RefreshAutoPreviewAsync().ConfigureAwait(true);
        var shownBefore = Profiles.ToList();
        await LoadProfilesAsync().ConfigureAwait(true);

        foreach (var row in Profiles.Where(shownBefore.Contains))
        {
            row.AutoPreview = autoPreview;
            _ = row.LoadStillAsync(stills);
        }

        _ = RefreshReadinessAsync();
        if (!firstStartHandled)
        {
            firstStartHandled = true;
            if (!await store.GetFirstStartNoticesSeenAsync().ConfigureAwait(true))
            {
                await navigator.GoToBabyMonitorReadinessAsync().ConfigureAwait(true);
            }
        }
    }

    private async Task RefreshAutoPreviewAsync()
    {
        try
        {
            autoPreview = await settings.GetAutoPreviewCamerasEnabledAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            autoPreview = false;
        }
    }

    private Task ShowPictureAsync(BabyMonitorProfileRow row)
    {
        row.RequestPicture();
        return row.LoadStillAsync(stills);
    }

    public void Disappearing()
    {
        foreach (var row in Profiles)
        {
            row.ReleasePicture();
        }

        ExitFullScreen();
        SetPageShown(false);
    }

    [RelayCommand]
    public void ExitFullScreen() => SetFullScreen(null);

    public void SetPageShown(bool shown)
    {
        pageShown = shown;
        if (shown && !attached)
        {
            attached = true;
            sessions.Changed += OnSessionsChanged;
            sessions.ProfilesChanged += OnProfilesChanged;
            visibility.VisibilityChanged += OnVisibilityChanged;
        }
        else if (!shown && attached)
        {
            attached = false;
            sessions.Changed -= OnSessionsChanged;
            sessions.ProfilesChanged -= OnProfilesChanged;
            visibility.VisibilityChanged -= OnVisibilityChanged;
        }

        Reconcile();
    }

    [RelayCommand]
    public async Task LoadProfilesAsync()
    {
        var outcome = await api.GetMyProfilesAsync(CancellationToken.None).ConfigureAwait(true);
        switch (outcome.Kind)
        {
            case ApiOutcomeKind.Ok when outcome.Value is { } profiles:
                mine = profiles;
                profilesLoaded = true;
                loadFailed = false;
                IsDisabled = false;
                Message = null;
                break;
            case ApiOutcomeKind.Disabled:
                mine = [];
                profilesLoaded = true;
                loadFailed = false;
                IsDisabled = true;
                Message = TurnedOffMessage;
                break;
            default:
                loadFailed = true;
                Message = "Could not load your rooms";
                break;
        }

        Reconcile();
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        var lastRun = await store.GetLastRunAsync().ConfigureAwait(true);
        var pick = mine.Where(profile => lastRun.Contains(profile.Id)).ToList();
        if (pick.Count == 0)
        {
            pick = [.. mine];
        }

        await StartProfilesAsync(
            pick.Take(BabyMonitorRuntime.MaxRunning).ToList(),
            pick.Skip(BabyMonitorRuntime.MaxRunning).ToList()).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task StopAllAsync() => sessions.StopAllAsync(StopReason.User, TimeSpan.FromSeconds(3));

    [RelayCommand]
    private Task OpenReadinessAsync()
    {
        ExitFullScreen();
        return navigator.GoToBabyMonitorReadinessAsync();
    }

    [RelayCommand]
    private Task OpenSettingsAsync() => navigator.GoToBabyMonitorSettingsAsync();

    private void OnFullScreenToggleRequested(BabyMonitorTileViewModel tile)
        => SetFullScreen(ReferenceEquals(FullScreenTile, tile) ? null : tile);

    private void SetFullScreen(BabyMonitorTileViewModel? tile)
    {
        FullScreenTile = tile;
        foreach (var each in Tiles)
        {
            each.IsFullScreen = ReferenceEquals(each, tile);
            each.IsShown = tile is null || each.IsFullScreen;
        }
    }

    private static void AddIfWrong(List<string> lines, ReadinessLight light, string text)
    {
        if (light is ReadinessLight.Red or ReadinessLight.Amber)
        {
            lines.Add(text);
        }
    }

    private async Task StartProfilesAsync(
        IReadOnlyList<BabyMonitorMyProfileResponse> profiles, IReadOnlyList<BabyMonitorMyProfileResponse>? leftOut = null)
    {
        if (profiles.Count == 0)
        {
            return;
        }

        var refused = await sessions.StartAsync(profiles, CancellationToken.None, [.. mine.Select(profile => profile.Id)]).ConfigureAwait(true);
        var notStarted = (leftOut ?? [])
            .Concat(profiles.Where(profile => refused.Contains(profile.Id)))
            .Select(profile => profile.Name)
            .ToList();
        Message = notStarted.Count > 0 ? $"{TooManyMessage}. Not started: {string.Join(", ", notStarted)}" : null;
    }

    private async Task ToggleAsync(BabyMonitorMyProfileResponse profile)
    {
        if (sessions.Snapshot.Any(view => view.ProfileId == profile.Id && view.Phase != MonitorPhase.Off))
        {
            await sessions.StopAsync(profile.Id).ConfigureAwait(true);
        }
        else
        {
            await StartProfilesAsync([profile]).ConfigureAwait(true);
        }
    }

    private async Task RefreshReadinessAsync()
    {
        try
        {
            var facts = await readiness.ReadAsync(CancellationToken.None).ConfigureAwait(true);
            var phoneSettings = await SettingsOrDefaultAsync().ConfigureAwait(true);
            var light = AlarmReadinessEvaluator.Summary(AlarmReadinessEvaluator.Evaluate(facts, mine, phoneSettings));
            ReadinessLight = light;
            ReadinessText = light switch
            {
                ReadinessLight.Red => "Alarm readiness: something will stop it",
                ReadinessLight.Amber => "Alarm readiness: needs a look",
                _ => "Alarm readiness: ok",
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ReadinessLight = ReadinessLight.Info;
            ReadinessText = "Alarm readiness: unknown";
        }
    }

    private async Task<BabyMonitorPhoneSettings> SettingsOrDefaultAsync()
    {
        try
        {
            return await store.GetSettingsAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BabyMonitorPhoneSettings.Default;
        }
    }

    private void OnSessionsChanged() => dispatcher.Post(Reconcile);

    private void OnVisibilityChanged(bool visible) => dispatcher.Post(Reconcile);

    private void OnProfilesChanged(Guid profileId) => dispatcher.Post(() => _ = LoadProfilesAsync());

    private void Reconcile()
    {
        var live = sessions.Snapshot.Where(view => view.Phase != MonitorPhase.Off).ToList();
        RemoveGoneTiles(live);
        UpsertTiles(live);

        var states = live
            .GroupBy(view => view.ProfileId)
            .ToDictionary(group => group.Key, group => BabyMonitorRoomStates.Worst(group.Select(BabyMonitorRoomStates.Of)));

        RebuildProfiles(states);
        UpdateProfileRows(states);

        WorstRoom = BabyMonitorRoomStates.Worst(states.Values.Concat(loadFailed ? [RoomState.FailedToLoad] : []));

        OnPropertyChanged(nameof(HasManyProfiles));
        OnPropertyChanged(nameof(ShowStart));
        OnPropertyChanged(nameof(ShowNoRooms));

        AnyRunning = live.Count > 0;
        if (!AnyRunning && collapsedStripSeverity is not null)
        {
            collapsedStripSeverity = null;
            RaiseOverlayChanged();
        }

        UpdateStrip(live);
        UpdateAttention();
    }

    private void RemoveGoneTiles(List<MonitorSessionView> live)
    {
        foreach (var gone in Tiles.Where(tile => live.All(view => view.ProfileId != tile.ProfileId)).ToList())
        {
            Tiles.Remove(gone);
            gone.FullScreenToggleRequested -= OnFullScreenToggleRequested;
            if (ReferenceEquals(gone, FullScreenTile))
            {
                SetFullScreen(null);
            }
        }
    }

    private void UpsertTiles(List<MonitorSessionView> live)
    {
        var active = PictureActive;
        foreach (var view in live)
        {
            var tile = Tiles.FirstOrDefault(candidate => candidate.ProfileId == view.ProfileId);
            if (tile is null)
            {
                var profile = mine.FirstOrDefault(candidate => candidate.Id == view.ProfileId);
                tile = new BabyMonitorTileViewModel(
                    view.ProfileId, view.ProfileName, profile?.CameraDeviceId, profile?.CameraName, profile?.CanControlCamera == true,
                    sessions, devices, () => sessionManager.BaseUrl, timeProvider, dispatcher, zone);
                tile.FullScreenToggleRequested += OnFullScreenToggleRequested;
                tile.IsShown = !IsFullScreen;
                Tiles.Add(tile);
            }

            tile.SetProfile(mine.FirstOrDefault(candidate => candidate.Id == view.ProfileId));
            tile.Apply(view);
            tile.PictureActive = active;
            if (active)
            {
                _ = tile.EnsurePadAsync();
            }
        }
    }

    private void RebuildProfiles(Dictionary<Guid, RoomState> states)
    {
        if (Profiles.Count != mine.Count || mine.Where((profile, index) => Profiles[index].Profile != profile).Any())
        {
            Profiles.Clear();
            foreach (var profile in mine)
            {
                BabyMonitorProfileRow? created = null;
                var row = new BabyMonitorProfileRow(profile, new AsyncRelayCommand(() => ToggleAsync(profile)), timeProvider, zone)
                {
                    State = StateOf(states, profile.Id),
                    AutoPreview = autoPreview,
                    ShowPictureCommand = new AsyncRelayCommand(() => ShowPictureAsync(created!)),
                };
                created = row;
                Profiles.Add(row);
                _ = row.LoadStillAsync(stills);
            }
        }
    }

    private void UpdateProfileRows(Dictionary<Guid, RoomState> states)
    {
        foreach (var row in Profiles)
        {
            var wasRunning = row.IsRunning;
            row.State = StateOf(states, row.Profile.Id);
            row.IsOnlyRoom = Profiles.Count == 1;

            if (!wasRunning && row.IsRunning)
            {
                row.ReleasePicture();
            }
            else if (wasRunning && !row.IsRunning)
            {
                _ = row.LoadStillAsync(stills);
            }
        }
    }

    private static RoomState StateOf(Dictionary<Guid, RoomState> states, Guid profileId) => states.GetValueOrDefault(profileId, RoomState.Idle);

    private void UpdateAttention()
    {
        var needing = Tiles.Where(tile => tile.NeedsAttention).ToList();
        if (!needing.SequenceEqual(Attention))
        {
            Attention.Clear();
            foreach (var tile in needing)
            {
                Attention.Add(tile);
            }
        }

        OnPropertyChanged(nameof(ShowFullScreenAttention));
        OnPropertyChanged(nameof(FullScreenSeverity));
    }

    private void UpdateStrip(IReadOnlyList<MonitorSessionView> live)
    {
        var signIn = live.Any(view => view.Loss == LossKind.SignInRequired);
        var noServer = live.Any(view => view.Loss == LossKind.NoServer);
        ServerLight = signIn || noServer ? ReadinessLight.Red : ReadinessLight.Green;
        ServerText = signIn ? "Server: sign in again" : noServer ? "Server: lost" : "Server: connected";
        var stale = live.Any(view => view.Loss == LossKind.EvaluatorStale);
        EvaluatorLight = stale ? ReadinessLight.Red : ReadinessLight.Green;
        EvaluatorText = stale ? "Watching: not running" : "Watching: ok";
    }
}
