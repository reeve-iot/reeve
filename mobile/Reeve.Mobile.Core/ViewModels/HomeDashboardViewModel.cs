using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Api.Contracts.Changes;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Household;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Scenes;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public sealed record RoomBandRow(Guid RoomId, string Name, string OnLabel, string Temperature, TileTone Tone)
{
    public bool HasOn => OnLabel.Length > 0;

    public bool HasTemperature => Temperature.Length > 0;
}

public sealed record ScenePill(SceneChip? Scene, string Text)
{
    public bool IsMore => Scene is null;

    public bool IsScene => Scene is not null;
}

public sealed record FavouriteRow(DeviceTileState Tile)
{
    public Guid DeviceId => Tile.DeviceId;

    public string Name => Tile.Name;

    public string IconKey => Tile.IconKey;

    public TileTone Tone => Tile.Tone;

    public string StatusLine => Tile.CompactLine;

    public bool CanToggle => Tile.CanToggle;

    public bool ToggleOn => Tile.ToggleOn;

    public bool ToggleEnabled => Tile.ToggleEnabled;
}

public sealed partial class HomeDashboardViewModel : ObservableObject, IDisposable, IHostTabActivation
{
    private readonly IReeveApiClient apiClient;
    private readonly DeviceList deviceList;
    private readonly IOfflineCacheStore offlineCacheStore;
    private readonly IDeviceUpdatesClient updatesClient;
    private readonly IFavouritesService favouritesService;
    private readonly IAppNavigator navigator;
    private readonly IApiConfigurationStore? apiConfigurationStore;
    private readonly Func<DateTimeOffset> clock;
    private readonly TimeProvider timeProvider;
    private readonly IViewModeService viewModeService;
    private readonly IChangeStripPresenter? changeStrip;
    private readonly ISessionService? sessionService;
    private readonly IFavouritesChangeSignal? favouritesChanged;
    private readonly IMainThreadDispatcher? mainThread;
    private readonly IBabyMonitorApiClient babyMonitorApi;
    private readonly IBabyMonitorSessions babyMonitor;
    private readonly IBabyMonitorShortcut babyMonitorShortcut;
    private readonly TileToggleRunner toggleRunner;
    private readonly HashSet<Guid> runningScenes = [];
    private IReadOnlyList<SceneChip> allScenes = [];
    private IReadOnlyList<BabyMonitorMyProfileResponse> babyMonitorMine = [];
    private readonly Lock offerGate = new();
    private bool babyMonitorResolved;
    private bool? reportedOffer;

    private ViewMode mode = ViewMode.Basic;
    private IReadOnlyList<RoomResponse> allRooms = [];
    private MainMeterDevicesResponse mainMeters = new([]);
    private static readonly TimeSpan MainMetersSpacing = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MainMetersSettle = TimeSpan.FromSeconds(1);
    private bool mainMetersDue;
    private long mainMetersChangedAt;
    private long? mainMetersAskedAt;
    private HashSet<Guid> givingDraw = [];
    private IReadOnlyList<Guid> favouriteIds = [];
    private DateTimeOffset capturedAtUtc;
    private DateTimeOffset lastUpdateAtUtc;
    private bool initialized;
    private bool shown;
    private bool awaitingList;
    private bool refreshOwed;
    private readonly AnswerOrder roomAnswers = new();
    private readonly AnswerOrder sceneAnswers = new();
    private long shownAnswer;

    public HomeDashboardViewModel(
        IReeveApiClient apiClient,
        DeviceList deviceList,
        IOfflineCacheStore offlineCacheStore,
        IDeviceUpdatesClient updatesClient,
        IFavouritesService favouritesService,
        IAppNavigator navigator,
        IBabyMonitorApiClient babyMonitorApi,
        IBabyMonitorSessions babyMonitor,
        IBabyMonitorShortcut babyMonitorShortcut,
        IViewModeService viewModeService,
        IApiConfigurationStore? apiConfigurationStore = null,
        Func<DateTimeOffset>? clock = null,
        TimeProvider? timeProvider = null,
        IChangeStripPresenter? changeStrip = null,
        ISessionService? sessionService = null,
        IFavouritesChangeSignal? favouritesChanged = null,
        IMainThreadDispatcher? mainThread = null)
    {
        this.apiClient = apiClient;
        this.deviceList = deviceList;
        this.offlineCacheStore = offlineCacheStore;
        this.updatesClient = updatesClient;
        this.favouritesService = favouritesService;
        this.navigator = navigator;
        this.apiConfigurationStore = apiConfigurationStore;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.changeStrip = changeStrip;
        this.sessionService = sessionService;
        this.favouritesChanged = favouritesChanged;
        this.mainThread = mainThread;
        this.viewModeService = viewModeService;
        this.babyMonitorApi = babyMonitorApi;
        this.babyMonitor = babyMonitor;
        this.babyMonitorShortcut = babyMonitorShortcut;
        toggleRunner = new TileToggleRunner(apiClient, deviceList, ShowToggleNotice);

        deviceList.Changed += OnDeviceListChanged;
        updatesClient.ListRefreshDue += OnListRefreshDue;
        updatesClient.DataChanged += OnDataChanged;
        updatesClient.InterruptedChanged += UpdateConnectionLine;
        this.babyMonitor.Changed += OnBabyMonitorSessionsChanged;
        if (favouritesChanged is not null)
        {
            favouritesChanged.Changed += OnFavouritesChanged;
        }
    }

    public void Dispose()
    {
        babyMonitor.Changed -= OnBabyMonitorSessionsChanged;
        deviceList.Changed -= OnDeviceListChanged;
        updatesClient.ListRefreshDue -= OnListRefreshDue;
        updatesClient.DataChanged -= OnDataChanged;
        updatesClient.InterruptedChanged -= UpdateConnectionLine;
        if (favouritesChanged is not null)
        {
            favouritesChanged.Changed -= OnFavouritesChanged;
        }
    }

    void IHostTabActivation.OnHostTabActivated() => _ = ObserveAsync(OnReappearingAsync());

    private void OnFavouritesChanged(object? sender, EventArgs e)
    {
        if (mainThread is null)
        {
            ReloadFavourites();
            return;
        }

        mainThread.Post(ReloadFavourites);
    }

    private void ReloadFavourites() => _ = ObserveAsync(ReloadFavouritesAsync(CancellationToken.None));

    private void OnListRefreshDue()
    {
        if (!initialized)
        {
            return;
        }

        if (IsRefreshing)
        {
            refreshOwed = true;
            return;
        }

        _ = LoadAsync(deviceList.GetAsync, CancellationToken.None);
    }

    private void OnDataChanged(ServerChanges changes)
    {
        if (!initialized)
        {
            return;
        }

        var accessChanged = sessionService?.CurrentUser is { } user && changes.Concerns(ChangeKind.Access, user.Id);
        var rooms = accessChanged || changes.Has(ChangeKind.Room);
        var scenes = accessChanged || changes.Has(ChangeKind.Scene);
        if (!rooms && !scenes)
        {
            return;
        }

        if (IsRefreshing)
        {
            refreshOwed = true;
            return;
        }

        if (rooms)
        {
            _ = ObserveAsync(ChangedRead.OnceMoreAsync(ReadRoomsNowAsync, timeProvider));
        }

        if (scenes && MobilePermissions.MayOfferScenes(sessionService?.CurrentUser))
        {
            _ = ObserveAsync(ChangedRead.OnceMoreAsync(ReadScenesNowAsync, timeProvider));
        }
    }

    private async Task ReadScenesNowAsync()
    {
        var ticket = sceneAnswers.Ask();
        var scenes = await apiClient.GetScenesAsync(CancellationToken.None);
        if (sceneAnswers.Take(ticket))
        {
            SyncScenes(SceneChipProjection.Project(scenes, runningSceneId: null));
        }
    }

    private async Task ReadRoomsNowAsync()
    {
        var ticket = roomAnswers.Ask();
        var rooms = await apiClient.GetRoomsAsync(CancellationToken.None);
        if (!roomAnswers.Take(ticket))
        {
            return;
        }

        allRooms = rooms as IReadOnlyList<RoomResponse> ?? rooms.ToList();
        if (shown)
        {
            RenderAll();
        }
    }

    private void LoadOwedRefresh()
    {
        if (refreshOwed)
        {
            refreshOwed = false;
            _ = LoadAsync(deviceList.GetAsync, CancellationToken.None);
        }
    }

    private IReadOnlyList<TypedDeviceSummaryResponse> Devices => deviceList.Current.Summaries();

    [ObservableProperty]
    public partial string Greeting { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DateLine { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsRefreshing { get; set; }

    [ObservableProperty]
    public partial bool IsOffline { get; set; }

    [ObservableProperty]
    public partial string AsOfTime { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConnectionLine { get; set; } = string.Empty;

    public ObservableCollection<HomeStat> Summary { get; } = [];

    public ObservableCollection<RoomBandRow> Rooms { get; } = [];

    public BatchObservableCollection<FavouriteRow> Favourites { get; } = [];

    [ObservableProperty]
    public partial bool HasFavourites { get; set; }

    [ObservableProperty]
    public partial bool HasSummary { get; set; }
    public BatchObservableCollection<DeviceTileState> UnsortedDevices { get; } = [];

    public ObservableCollection<SceneChip> Scenes { get; } = [];

    public ObservableCollection<ScenePill> ScenePills { get; } = [];

    [ObservableProperty]
    public partial bool HasScenes { get; set; }

    public event Action<SceneListSheetViewModel>? AllScenesRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoRooms))]
    public partial bool HasRooms { get; set; }

    public bool HasNoRooms => !HasRooms;

    [ObservableProperty]
    public partial string UnsortedHead { get; set; } = "Everything, unsorted · 0";

    [ObservableProperty]
    public partial string WebAppUrl { get; set; } = string.Empty;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (initialized)
        {
            return;
        }

        initialized = true;
        await updatesClient.StartAsync(cancellationToken);
        await LoadAsync(deviceList.GetAsync, cancellationToken);
    }

    public async Task OnReappearingAsync(CancellationToken cancellationToken = default)
    {
        UpdateBabyMonitorEntry();
        RefreshHeading();
        await ReloadFavouritesAsync(cancellationToken);
    }

    private async Task ReloadFavouritesAsync(CancellationToken cancellationToken)
    {
        if (!initialized || deviceList.Current.Devices.IsEmpty)
        {
            return;
        }

        favouriteIds = await SafeFavouritesAsync(Guarded(() => favouritesService.GetAsync(cancellationToken)));
        RenderFavourites();
    }

    [RelayCommand]
    private Task RefreshAsync() => RefreshAsync(CancellationToken.None);

    [RelayCommand]
    private Task TryAgainAsync() => RefreshAsync(CancellationToken.None);

    public Task RefreshAsync(CancellationToken cancellationToken) => LoadAsync(deviceList.RefreshAsync, cancellationToken);

    private async Task LoadAsync(
        Func<CancellationToken, Task<DeviceListSnapshot.Answered>> readDevices,
        CancellationToken cancellationToken)
    {
        if (IsRefreshing)
        {
            return;
        }

        IsRefreshing = true;
        awaitingList = true;
        RefreshHeading();
        var babyMonitorTask = RefreshBabyMonitorEntryAsync(cancellationToken);

        try
        {
            await LoadWebAppUrlAsync(cancellationToken);

            var devicesTask = Guarded(() => readDevices(cancellationToken));
            var roomsTicket = roomAnswers.Ask();
            var scenesTicket = sceneAnswers.Ask();
            var roomsTask = Guarded(() => apiClient.GetRoomsAsync(cancellationToken));
            var favouritesTask = Guarded(() => favouritesService.GetAsync(cancellationToken));
            var mainMetersTask = Guarded(() => apiClient.GetMainMeterDevicesAsync(cancellationToken));
            var scenesTask = MobilePermissions.MayOfferScenes(sessionService?.CurrentUser)
                ? Guarded(() => apiClient.GetScenesAsync(cancellationToken))
                : Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>([]);

            IReadOnlyCollection<RoomResponse> rooms;
            try
            {
                await devicesTask;

                try
                {
                    rooms = await roomsTask;
                }
                catch (ApiException ex) when (ex.StatusCode == (int)HttpStatusCode.Forbidden)
                {
                    rooms = [];
                }
            }
            catch
            {
                await ObserveAsync(roomsTask);
                await ObserveAsync(mainMetersTask);
                favouriteIds = await SafeFavouritesAsync(favouritesTask);
                mode = viewModeService.Current;
                await RenderScenesAsync(scenesTask, scenesTicket);
                await FallBackToCacheAsync(cancellationToken);
                return;
            }

            var favourites = await SafeFavouritesAsync(favouritesTask);
            mainMeters = await SafeMainMetersAsync(mainMetersTask);
            mode = await viewModeService.RefreshIfOlderThanAsync(ViewModeMaxAge, cancellationToken);

            allRooms = roomAnswers.Take(roomsTicket) ? rooms as IReadOnlyList<RoomResponse> ?? rooms.ToList() : allRooms;
            favouriteIds = favourites;
            awaitingList = false;
            ShowAnswer();
            givingDraw = NamedGivingDraw();

            await RenderScenesAsync(scenesTask, scenesTicket);

            if (deviceList.Current is DeviceListSnapshot.Answered current)
            {
                await offlineCacheStore.SaveDashboardAsync(
                    new DashboardSnapshot(rooms, current.Summaries(), capturedAtUtc), cancellationToken);
            }
        }
        finally
        {
            awaitingList = false;
            try
            {
                await ObserveAsync(babyMonitorTask);
            }
            finally
            {
                IsRefreshing = false;
                LoadOwedRefresh();
            }
        }
    }

    [ObservableProperty]
    public partial bool ShowBabyMonitorEntry { get; set; }

    [ObservableProperty]
    public partial string BabyMonitorStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial TileTone BabyMonitorTone { get; set; } = TileTone.Ok;

    [RelayCommand]
    private Task OpenBabyMonitorAsync() => navigator.GoToBabyMonitorAsync();

    private void OnBabyMonitorSessionsChanged() => UpdateBabyMonitorEntry();

    private async Task RefreshBabyMonitorEntryAsync(CancellationToken cancellationToken)
    {
        if (BabyMonitorFlag)
        {
            try
            {
                var outcome = await babyMonitorApi.GetMyProfilesAsync(cancellationToken);
                if (outcome is { Kind: ApiOutcomeKind.Ok, Value: { } profiles })
                {
                    babyMonitorMine = profiles;
                    babyMonitorResolved = true;
                }
                else if (outcome.Kind == ApiOutcomeKind.Disabled)
                {
                    babyMonitorMine = [];
                    babyMonitorResolved = true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }
        else
        {
            babyMonitorResolved = true;
        }

        UpdateBabyMonitorEntry();
    }

    private bool BabyMonitorFlag => sessionService?.CurrentUser?.Features?.BabyMonitor == true;

    private void UpdateBabyMonitorEntry()
    {
        var show = (BabyMonitorFlag && babyMonitorMine.Count > 0)
            || babyMonitor.Snapshot.Any(view => view.Phase != MonitorPhase.Off);
        ShowBabyMonitorEntry = show;
        var line = BabyMonitorEntryStatus.Describe(babyMonitorMine, babyMonitor.Snapshot);
        BabyMonitorStatus = line.Text;
        BabyMonitorTone = line.Tone;
        if (babyMonitorResolved)
        {
            ReportShortcutOffer(show);
        }
    }

    private void ReportShortcutOffer(bool offered)
    {
        lock (offerGate)
        {
            if (reportedOffer == offered)
            {
                return;
            }

            reportedOffer = offered;
        }

        _ = OfferShortcutAsync(offered);
    }

    private async Task OfferShortcutAsync(bool offered)
    {
        try
        {
            await babyMonitorShortcut.SetOfferedAsync(offered);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    private void ShowAnswer()
    {
        shownAnswer = deviceList.Current is DeviceListSnapshot.Answered answered ? answered.AnswerNumber : 0;
        capturedAtUtc = clock();
        lastUpdateAtUtc = capturedAtUtc;
        IsOffline = false;
        AsOfTime = FormatHhmm(ToLocal(capturedAtUtc));
        UpdateConnectionLine();
        RenderAll();
    }

    private async Task FallBackToCacheAsync(CancellationToken cancellationToken)
    {
        var cached = await offlineCacheStore.LoadDashboardAsync(cancellationToken);
        awaitingList = false;
        if (cached is not null)
        {
            deviceList.OfferSaved(cached.Devices);
            allRooms = cached.Rooms as IReadOnlyList<RoomResponse> ?? cached.Rooms.ToList();
        }

        var held = deviceList.Current;
        if (cached is null && held is DeviceListSnapshot.Empty)
        {
            allRooms = [];
            favouriteIds = [];
            IsOffline = true;
            AsOfTime = string.Empty;
            RenderAll();
            return;
        }

        if (held is DeviceListSnapshot.Answered answered)
        {
            capturedAtUtc = lastUpdateAtUtc == default ? answered.FetchedAt : lastUpdateAtUtc;
        }
        else if (cached is not null)
        {
            capturedAtUtc = cached.CapturedAtUtc;
        }

        IsOffline = true;
        AsOfTime = capturedAtUtc == default ? string.Empty : FormatHhmm(ToLocal(capturedAtUtc));
        RenderAll();
    }

    partial void OnIsOfflineChanged(bool value) => UpdateConnectionLine();

    private void UpdateConnectionLine() =>
        ConnectionLine = updatesClient.IsInterrupted && !IsOffline && lastUpdateAtUtc != default
            ? $"Not connected. Showing the state from {FormatHhmm(ToLocal(lastUpdateAtUtc))}."
            : string.Empty;

    private static readonly TimeSpan ViewModeMaxAge = TimeSpan.FromSeconds(10);

    public ViewMode ViewMode => mode;

    private bool IsShown(TypedDeviceSummaryResponse device) => DeviceVisibility.IsShown(device, mode);

    private HouseholdCounts ProjectCounts() => HouseholdCounts.From(Devices, allRooms, IsShown, mainMeters.Draw);

    private void RenderAll()
    {
        shown = true;
        RefreshHeading();
        ApplyCounts(ProjectCounts());
        HasRooms = Rooms.Count > 0;
        UnsortedHead = $"Everything, unsorted · {Devices.Count(IsShown)}";

        RenderFavourites();
        RenderUnsorted();
    }

    private void ApplyCounts(HouseholdCounts counts)
    {
        SyncSummary(counts.Summary);
        SyncRooms(counts.Rooms);
    }

    private void RefreshHeading()
    {
        var local = ToLocal(clock());
        Greeting = HomeGreeting.For(local);
        DateLine = HomeGreeting.DateLine(local);
    }

    private void RenderFavourites()
    {
        var tiles = favouriteIds
            .Select(id => deviceList.Current.Find(id)?.Summary)
            .Where(d => d is not null && IsShown(d))
            .Select(d => ToFavouriteRow(d!))
            .Take(4)
            .ToList();

        Favourites.Clear();
        Favourites.AddRange(tiles);
        HasFavourites = tiles.Count > 0;
    }

    private FavouriteRow ToFavouriteRow(TypedDeviceSummaryResponse device) => new(DeviceTileState.From(device, clock()));

    private void RenderUnsorted()
    {
        UnsortedDevices.Clear();
        if (HasRooms)
        {
            return;
        }

        var tiles = Devices
            .Where(IsShown)
            .Select(d => DeviceTileState.From(d, clock()))
            .ToList();

        UnsortedDevices.AddRange(tiles);
    }

    private void SyncSummary(IReadOnlyList<HomeStat> stats)
    {
        if (Summary.Count == stats.Count && Summary.Select(s => s.Kind).SequenceEqual(stats.Select(s => s.Kind)))
        {
            for (var i = 0; i < stats.Count; i++)
            {
                if (Summary[i] != stats[i])
                {
                    Summary[i] = stats[i];
                }
            }
        }
        else
        {
            Summary.Clear();
            foreach (var stat in stats)
            {
                Summary.Add(stat);
            }
        }

        HasSummary = Summary.Count > 0;
    }

    private void SyncRooms(IReadOnlyList<RoomCount> rooms)
    {
        var rows = rooms
            .Select(r => new RoomBandRow(
                r.RoomId,
                r.Name,
                r.LightsOn switch { 0 => string.Empty, 1 => "1 light on", var n => $"{n} lights on" },
                r.Temperature ?? string.Empty,
                r.LightsOn > 0 ? TileTone.Warn : TileTone.None))
            .ToList();

        var sameShape = Rooms.Count == rows.Count &&
            Rooms.Select(r => r.RoomId).SequenceEqual(rows.Select(r => r.RoomId));

        if (sameShape)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (Rooms[i] != rows[i])
                {
                    Rooms[i] = rows[i];
                }
            }

            return;
        }

        Rooms.Clear();
        foreach (var row in rows)
        {
            Rooms.Add(row);
        }
    }

    private async Task RenderScenesAsync(Task<IReadOnlyCollection<SceneSummaryResponse>> scenesTask, long ticket)
    {
        try
        {
            var scenes = await scenesTask;
            if (sceneAnswers.Take(ticket))
            {
                SyncScenes(SceneChipProjection.Project(scenes, runningSceneId: null));
            }
        }
        catch
        {
        }
    }

    private void SyncScenes(IReadOnlyList<SceneChip> chips)
    {
        var sameShape = Scenes.Count == chips.Count &&
            Scenes.Select(c => c.Id).SequenceEqual(chips.Select(c => c.Id));

        if (sameShape)
        {
            for (var i = 0; i < chips.Count; i++)
            {
                if (Scenes[i] != chips[i])
                {
                    Scenes[i] = chips[i];
                }
            }
        }
        else
        {
            Scenes.Clear();
            foreach (var chip in chips)
            {
                Scenes.Add(chip);
            }
        }

        allScenes = chips;
        SyncScenePills(SceneChipProjection.Split(chips));
        HasScenes = Scenes.Count > 0;
    }

    private void SyncScenePills(SceneChipSplit split)
    {
        var pills = split.Visible.Select(chip => new ScenePill(chip, chip.Name)).ToList();
        if (split.HasMore)
        {
            pills.Add(new ScenePill(null, split.MoreLabel));
        }

        var sameShape = ScenePills.Count == pills.Count && ScenePills.Zip(pills).All(pair => pair.First.Scene?.Id == pair.Second.Scene?.Id);
        if (sameShape)
        {
            for (var i = 0; i < pills.Count; i++)
            {
                if (ScenePills[i] != pills[i])
                {
                    ScenePills[i] = pills[i];
                }
            }

            return;
        }

        ScenePills.Clear();
        foreach (var pill in pills)
        {
            ScenePills.Add(pill);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ScenePillTapped(ScenePill? pill)
    {
        if (pill is null)
        {
            return Task.CompletedTask;
        }

        if (pill.Scene is { } scene)
        {
            return RunSceneAsync(scene);
        }

        ShowAllScenes();
        return Task.CompletedTask;
    }

    private void ShowAllScenes() =>
        AllScenesRequested?.Invoke(new SceneListSheetViewModel(allScenes, RunSceneAsync));

    private void OnDeviceListChanged(DeviceListChange change)
    {
        switch (change)
        {
            case DeviceListChange.DevicePatched patched:
                if (patched.FromServer)
                {
                    lastUpdateAtUtc = clock();
                }

                ShowPatched(patched.DeviceId);
                break;
            case DeviceListChange.Replaced:
                if (shown && !awaitingList
                    && deviceList.Current is DeviceListSnapshot.Answered answered && answered.AnswerNumber != shownAnswer)
                {
                    ShowAnswer();
                    AskWhenDrawChanged();
                }

                break;
            case DeviceListChange.Forgotten:
                break;
        }
    }

    private void ShowPatched(Guid deviceId)
    {
        if (!shown || deviceList.Current.Find(deviceId)?.Summary is not { } updated)
        {
            return;
        }

        ReplaceFavouriteInPlace(updated);
        if (!HasRooms)
        {
            ReplaceTileInPlace(UnsortedDevices, DeviceTileState.From(updated, clock()));
        }

        ApplyCounts(ProjectCounts());
        AskWhenDrawChanged();
    }

    private void AskWhenDrawChanged()
    {
        var giving = NamedGivingDraw();
        if (giving.SetEquals(givingDraw))
        {
            return;
        }

        givingDraw = giving;
        _ = ObserveAsync(AskForMainMetersAsync());
    }

    private HashSet<Guid> NamedGivingDraw() =>
        [.. Devices.Where(device => IsNamedByMainMeters(device.Id) && GivesDraw(device)).Select(device => device.Id)];

    private bool GivesDraw(TypedDeviceSummaryResponse device) =>
        HomeReadings.GivesDraw(device, mainMeters.Mains.FirstOrDefault(main => main.DeviceId == device.Id)?.SourceProperty);

    private async Task AskForMainMetersAsync()
    {
        mainMetersChangedAt = timeProvider.GetTimestamp();
        if (mainMetersDue)
        {
            return;
        }

        mainMetersDue = true;
        long askedAt;
        do
        {
            var spacing = mainMetersAskedAt is { } last ? MainMetersSpacing - timeProvider.GetElapsedTime(last) : TimeSpan.Zero;
            await Task.Delay(spacing > MainMetersSettle ? spacing : MainMetersSettle, timeProvider);
            askedAt = timeProvider.GetTimestamp();
            mainMetersAskedAt = askedAt;
            await RefreshMainMetersAsync();
        }
        while (timeProvider.GetElapsedTime(mainMetersChangedAt, askedAt) < MainMetersSettle);
        mainMetersDue = false;
    }

    private void ReplaceFavouriteInPlace(TypedDeviceSummaryResponse device)
    {
        for (var i = 0; i < Favourites.Count; i++)
        {
            if (Favourites[i].DeviceId == device.Id)
            {
                Favourites[i] = ToFavouriteRow(device);
                return;
            }
        }
    }

    private static void ReplaceTileInPlace(IList<DeviceTileState> collection, DeviceTileState tile)
    {
        for (var i = 0; i < collection.Count; i++)
        {
            if (collection[i].DeviceId == tile.DeviceId)
            {
                collection[i] = tile;
                return;
            }
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ToggleDeviceAsync(Guid deviceId) => toggleRunner.RunAsync(deviceId);

    private void ShowToggleNotice(string notice)
    {
        if (notice.Length > 0)
        {
            changeStrip?.Show(new ChangeStripState(notice, Visible: true));
        }
    }

    [RelayCommand]
    private Task RoomBandTapped(Guid roomId) => navigator.GoToDevicesAsync(roomId == Guid.Empty ? null : roomId);

    [RelayCommand]
    private Task TileTapped(Guid deviceId) => navigator.GoToDeviceAsync(deviceId);

    private async Task RunSceneAsync(SceneChip? chip)
    {
        if (chip is null || !runningScenes.Add(chip.Id))
        {
            return;
        }

        try
        {
            var result = await apiClient.ActivateSceneAsync(chip.Id, CancellationToken.None);
            changeStrip?.Show(ChangeStrip.FromSceneActivation(result));
        }
        catch
        {
            changeStrip?.Show(ChangeStrip.Failure());
        }
        finally
        {
            runningScenes.Remove(chip.Id);
        }
    }

    private async Task<IReadOnlyList<Guid>> SafeFavouritesAsync(Task<IReadOnlyList<Guid>> favouritesTask)
    {
        try
        {
            return await favouritesTask;
        }
        catch
        {
            return favouriteIds;
        }
    }

    private async Task RefreshMainMetersAsync()
    {
        mainMeters = await SafeMainMetersAsync(Guarded(() => apiClient.GetMainMeterDevicesAsync(CancellationToken.None)));
        givingDraw = NamedGivingDraw();
        ApplyCounts(ProjectCounts());
    }

    private bool IsNamedByMainMeters(Guid deviceId) =>
        mainMeters.Mains.Any(main => main.DeviceId == deviceId || main.SubMeterDeviceIds.Contains(deviceId));

    private async Task<MainMeterDevicesResponse> SafeMainMetersAsync(Task<MainMeterDevicesResponse> mainMetersTask)
    {
        try
        {
            return await mainMetersTask;
        }
        catch
        {
            return mainMeters;
        }
    }

    private static Task<T> Guarded<T>(Func<Task<T>> start)
    {
        try
        {
            return start();
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    private static async Task ObserveAsync(Task task)
    {
        await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private DateTimeOffset ToLocal(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, timeProvider.LocalTimeZone);

    private static string FormatHhmm(DateTimeOffset time) =>
        time.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    public async Task LoadWebAppUrlAsync(CancellationToken cancellationToken = default)
    {
        if (apiConfigurationStore is null)
        {
            return;
        }

        try
        {
            WebAppUrl = await apiConfigurationStore.GetBaseUrlAsync(cancellationToken) ?? string.Empty;
        }
        catch
        {
        }
    }
}
