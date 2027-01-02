using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Api.Contracts.Changes;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Core.ViewModels;

public sealed partial class HomeViewModel : ObservableObject, IDisposable, IHostTabActivation
{
    private readonly IReeveApiClient apiClient;
    private readonly DeviceList deviceList;
    private readonly IOfflineCacheStore offlineCacheStore;
    private readonly IAppNavigator navigator;
    private readonly IDeviceUpdatesClient updatesClient;
    private readonly IOnboardingHandlerRegistry? onboardingRegistry;
    private readonly DevicesFilterState? devicesFilterState;
    private readonly IViewModeService viewModeService;
    private ViewMode listMode = ViewMode.Basic;
    private bool initialized;
    private bool shown;
    private bool awaitingList;
    private bool refreshOwed;
    private bool roomsForbidden;
    private long shownAnswer;
    private Dictionary<Guid, (Guid? RoomId, string? RoomName, string Name, string Type)> shownAs = [];
    private CancellationTokenSource? searchDebounce;
    private readonly TileToggleRunner toggleRunner;
    private readonly TimeProvider timeProvider;
    private readonly AnswerOrder roomAnswers = new();

    public HomeViewModel(IReeveApiClient apiClient, DeviceList deviceList, IOfflineCacheStore offlineCacheStore, IAppNavigator navigator, IDeviceUpdatesClient updatesClient, IViewModeService viewModeService, IOnboardingHandlerRegistry? onboardingRegistry = null, DevicesFilterState? devicesFilterState = null, TimeProvider? timeProvider = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.apiClient = apiClient;
        this.deviceList = deviceList;
        this.offlineCacheStore = offlineCacheStore;
        this.navigator = navigator;
        this.updatesClient = updatesClient;
        this.onboardingRegistry = onboardingRegistry;
        this.devicesFilterState = devicesFilterState;
        this.viewModeService = viewModeService;
        toggleRunner = new TileToggleRunner(apiClient, deviceList, notice => ToggleNotice = notice);
        RoomOptions.Add(new SelectableOption(null, "All rooms"));
        CategoryOptions.Add(new SelectableOption(null, "All categories"));

        deviceList.Changed += OnDeviceListChanged;
        updatesClient.ListRefreshDue += OnListRefreshDue;
        updatesClient.DataChanged += OnDataChanged;
    }

    public void Dispose()
    {
        deviceList.Changed -= OnDeviceListChanged;
        updatesClient.ListRefreshDue -= OnListRefreshDue;
        updatesClient.DataChanged -= OnDataChanged;
    }

    private void OnListRefreshDue()
    {
        if (!initialized)
        {
            return;
        }

        if (IsBusy)
        {
            refreshOwed = true;
            return;
        }

        _ = LoadAsync(deviceList.GetAsync, CancellationToken.None);
    }

    private void OnDataChanged(ServerChanges changes)
    {
        if (!initialized || !changes.Has(ChangeKind.Room))
        {
            return;
        }

        if (IsBusy)
        {
            refreshOwed = true;
            return;
        }

        _ = ObserveAsync(ReadRoomsAgainAsync());
    }

    private Task ReadRoomsAgainAsync() => ChangedRead.OnceMoreAsync(ReadRoomsNowAsync, timeProvider);

    private async Task ReadRoomsNowAsync()
    {
        var ticket = roomAnswers.Ask();
        var (rooms, forbidden) = await ReadRoomsAsync(apiClient.GetRoomsAsync(CancellationToken.None));
        if (!roomAnswers.Take(ticket))
        {
            return;
        }

        roomsForbidden = forbidden;
        Rooms = AsList(rooms);
        if (shown)
        {
            RebuildList();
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

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsUsingOfflineData { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToggleNotice))]
    public partial string ToggleNotice { get; set; } = string.Empty;

    public bool HasToggleNotice => ToggleNotice.Length > 0;

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? SelectedRoomId { get; set; }

    [ObservableProperty]
    public partial string? SelectedCategoryId { get; set; }
    public ObservableCollection<SelectableOption> RoomOptions { get; } = [];

    public ObservableCollection<SelectableOption> CategoryOptions { get; } = [];

    public BatchObservableCollection<TypedDeviceSummaryResponse> VisibleDevices { get; } = [];

    public IReadOnlyList<TypedDeviceSummaryResponse> AllDevices() =>
        Visible(deviceList.Current.Summaries()).OrderBy(device => device.RoomName)
            .ThenBy(device => device.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public IReadOnlyList<RoomResponse> Rooms { get; private set; } = [];

    public ViewMode ViewMode => listMode;


    private TypedDeviceSummaryResponse[] Visible(IEnumerable<TypedDeviceSummaryResponse> devices) =>
        devices.Where(device => DeviceVisibility.IsShown(device, listMode)).ToArray();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ApplyPendingRoomPreselect();

        if (initialized)
        {
            return;
        }

        initialized = true;
        await updatesClient.StartAsync(cancellationToken);
        await LoadAsync(deviceList.GetAsync, cancellationToken);
    }

    void IHostTabActivation.OnHostTabActivated() => ApplyPendingRoomPreselect();

    private void ApplyPendingRoomPreselect()
    {
        if (devicesFilterState is null)
        {
            return;
        }

        if (devicesFilterState.PendingRoomId is Guid roomId)
        {
            SelectedRoomId = roomId.ToString();
        }

        devicesFilterState.Clear();
    }

    private void OnDeviceListChanged(DeviceListChange change)
    {
        if (!shown)
        {
            return;
        }

        switch (change)
        {
            case DeviceListChange.DevicePatched patched:
                ShowPatched(patched.DeviceId);
                break;
            case DeviceListChange.Replaced:
                if (!awaitingList && deviceList.Current is DeviceListSnapshot.Answered answered && answered.AnswerNumber != shownAnswer)
                {
                    IsUsingOfflineData = false;
                    ShowList();
                }

                break;
            case DeviceListChange.Forgotten:
                break;
        }
    }

    private void ShowPatched(Guid deviceId)
    {
        if (deviceList.Current.Find(deviceId)?.Summary is not { } updated)
        {
            return;
        }

        if (shownAs.TryGetValue(deviceId, out var placed) && placed != Placed(updated))
        {
            RebuildList();
            return;
        }

        var visibleIndex = IndexOfVisible(deviceId);
        var passesFilter = DeviceVisibility.IsShown(updated, listMode) && PassesFilter(updated);
        if (visibleIndex >= 0 && passesFilter)
        {
            VisibleDevices[visibleIndex] = updated;
        }
        else if ((visibleIndex >= 0) != passesFilter)
        {
            ApplyFilters();
        }
    }

    private static (Guid? RoomId, string? RoomName, string Name, string Type) Placed(TypedDeviceSummaryResponse device) =>
        (device.RoomId, device.RoomName, device.FriendlyName, device.DeviceType);

    private void ShowList()
    {
        shown = true;
        shownAnswer = deviceList.Current is DeviceListSnapshot.Answered answered ? answered.AnswerNumber : 0;
        RebuildList();
    }

    private void RebuildList()
    {
        var devices = AllDevices();
        shownAs = devices.ToDictionary(device => device.Id, Placed);
        var roomOptions = roomsForbidden
            ? BuildRoomOptionsFromDevices(devices)
            : Rooms.Select(room => new SelectableOption(room.Id.ToString(), $"{room.Name} ({devices.Count(device => device.RoomId == room.Id)})"));
        ApplyOptions(RoomOptions, roomOptions, "All rooms");
        ApplyOptions(CategoryOptions, BuildCategoryOptions(devices), "All categories");
        ApplyFilters();
    }

    private int IndexOfVisible(Guid deviceId)
    {
        for (var i = 0; i < VisibleDevices.Count; i++)
        {
            if (VisibleDevices[i].Id == deviceId)
            {
                return i;
            }
        }

        return -1;
    }

    private async Task ResumePendingOnboardingAsync(CancellationToken cancellationToken)
    {
        if (onboardingRegistry is null)
        {
            return;
        }

        try
        {
            await onboardingRegistry.ResumeAllPendingAsync(cancellationToken);
        }
        catch
        {
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        searchDebounce?.Cancel();
        searchDebounce?.Dispose();
        searchDebounce = new CancellationTokenSource();
        _ = ApplyFiltersWithDebounceAsync(searchDebounce.Token);
    }

    private async Task ApplyFiltersWithDebounceAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(300, token);
            ApplyFilters();
        }
        catch (OperationCanceledException)
        {
        }
    }

    partial void OnSelectedRoomIdChanged(string? value)
    {
        ApplyFilters();
    }

    partial void OnSelectedCategoryIdChanged(string? value)
    {
        ApplyFilters();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await RefreshAsync(CancellationToken.None);
    }

    public Task RefreshAsync(CancellationToken cancellationToken) => LoadAsync(deviceList.RefreshAsync, cancellationToken);

    private async Task LoadAsync(
        Func<CancellationToken, Task<DeviceListSnapshot.Answered>> readDevices,
        CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        awaitingList = true;
        StatusMessage = string.Empty;
        ToggleNotice = string.Empty;
        Task<ViewMode> viewModeTask = Task.FromResult(listMode);
        var devicesRead = false;

        try
        {
            var devicesTask = InvokeAsync(() => readDevices(cancellationToken));
            var roomsTicket = roomAnswers.Ask();
            var roomsTask = InvokeAsync(() => apiClient.GetRoomsAsync(cancellationToken));
            viewModeTask = viewModeService.RefreshAsync(cancellationToken);

            try
            {
                await devicesTask;
                devicesRead = true;
            }
            catch
            {
                await ObserveAsync(roomsTask);
                throw;
            }

            var (rooms, forbidden) = await ReadRoomsAsync(roomsTask);
            if (!roomAnswers.Take(roomsTicket))
            {
                (rooms, forbidden) = (Rooms, roomsForbidden);
            }

            listMode = await viewModeTask;
            await ShowServerListAsync(rooms, forbidden, cancellationToken);
        }
        catch (Exception exception)
        {
            await ShowFallbackAsync(exception, viewModeTask, devicesRead, cancellationToken);
        }
        finally
        {
            awaitingList = false;
            IsBusy = false;
            LoadOwedRefresh();
        }
    }

    private static async Task<(IReadOnlyCollection<RoomResponse> Rooms, bool Forbidden)> ReadRoomsAsync(
        Task<IReadOnlyCollection<RoomResponse>> roomsTask)
    {
        try
        {
            return (await roomsTask, false);
        }
        catch (ApiException apiException) when (apiException.StatusCode == (int)HttpStatusCode.Forbidden)
        {
            return ([], true);
        }
    }

    private async Task ShowServerListAsync(
        IReadOnlyCollection<RoomResponse> rooms,
        bool forbidden,
        CancellationToken cancellationToken)
    {
        awaitingList = false;
        roomsForbidden = forbidden;
        Rooms = AsList(rooms);

        IsUsingOfflineData = false;
        ShowList();
        StatusMessage = $"Loaded {AllDevices().Count} devices from the server.";
        if (deviceList.Current is DeviceListSnapshot.Answered current)
        {
            var devices = current.Summaries();
            await offlineCacheStore.SaveDashboardAsync(new DashboardSnapshot(rooms, devices, DateTimeOffset.UtcNow), cancellationToken);
            await offlineCacheStore.PruneDeviceCacheAsync(devices.Select(device => device.Id).ToArray(), cancellationToken);
        }

        await ResumePendingOnboardingAsync(cancellationToken);
    }

    private async Task ShowFallbackAsync(
        Exception exception,
        Task<ViewMode> viewModeTask,
        bool devicesRead,
        CancellationToken cancellationToken)
    {
        await ObserveAsync(viewModeTask);
        if (viewModeTask.IsCompletedSuccessfully)
        {
            listMode = viewModeTask.Result;
        }

        var cached = await offlineCacheStore.LoadDashboardAsync(cancellationToken);
        awaitingList = false;
        if (cached is not null)
        {
            deviceList.OfferSaved(cached.Devices);
        }

        var held = deviceList.Current;
        if (cached is null && (devicesRead || held is DeviceListSnapshot.Empty))
        {
            shown = true;
            VisibleDevices.Clear();
            StatusMessage = exception.Message;
            return;
        }

        ShowHeldList(held, cached);
    }

    private void ShowHeldList(DeviceListSnapshot held, DashboardSnapshot? cached)
    {
        if (cached is not null)
        {
            roomsForbidden = false;
            Rooms = AsList(cached.Rooms);
        }

        IsUsingOfflineData = true;
        ShowList();
        var asOf = held is DeviceListSnapshot.Answered answered ? answered.FetchedAt : cached?.CapturedAtUtc;
        if (asOf is { } time)
        {
            StatusMessage = $"Showing cached data from {time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}.";
        }
    }

    private static IReadOnlyList<RoomResponse> AsList(IReadOnlyCollection<RoomResponse> rooms) =>
        rooms as IReadOnlyList<RoomResponse> ?? rooms.ToArray();

    [RelayCommand]
    private Task OpenDeviceAsync(TypedDeviceSummaryResponse? device)
    {
        return device is null ? Task.CompletedTask : navigator.GoToDeviceAsync(device.Id);
    }

    public Task ToggleDeviceAsync(Guid deviceId) => toggleRunner.RunAsync(deviceId);

    [RelayCommand]
    private Task AddDeviceAsync()
    {
        return navigator.GoToOnboardingAsync();
    }

    private bool PassesFilter(TypedDeviceSummaryResponse device)
    {
        if (!string.IsNullOrWhiteSpace(SelectedRoomId) && Guid.TryParse(SelectedRoomId, out var roomId) && device.RoomId != roomId)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(SelectedCategoryId) && Guid.TryParse(SelectedCategoryId, out var categoryId) && device.CategoryId != categoryId)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            return device.FriendlyName.Contains(SearchText, StringComparison.OrdinalIgnoreCase)
                || (device.RoomName?.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ?? false)
                || (device.CategoryName?.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ?? false)
                || device.Availability.Contains(SearchText, StringComparison.OrdinalIgnoreCase)
                || device.Freshness.Contains(SearchText, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private void ApplyFilters()
    {
        var devices = AllDevices();
        var filtered = devices.Where(PassesFilter).ToArray();
        VisibleDevices.Clear();
        VisibleDevices.AddRange(filtered);

        if (devices.Count > 0)
        {
            StatusMessage = IsUsingOfflineData
                ? $"Showing {filtered.Length} cached devices."
                : $"Showing {filtered.Length} live devices.";
        }
    }

    private static async Task<T> InvokeAsync<T>(Func<Task<T>> fetch) => await fetch();

    private static async Task ObserveAsync(Task task)
    {
        await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private static IEnumerable<SelectableOption> BuildRoomOptionsFromDevices(IEnumerable<TypedDeviceSummaryResponse> devices)
    {
        return devices
            .Where(device => device.RoomId.HasValue && !string.IsNullOrWhiteSpace(device.RoomName))
            .GroupBy(device => device.RoomId!.Value)
            .Select(group => new SelectableOption(
                group.Key.ToString(),
                $"{group.First().RoomName} ({group.Count()})"));
    }

    private static IEnumerable<SelectableOption> BuildCategoryOptions(IEnumerable<TypedDeviceSummaryResponse> devices)
    {
        return devices
            .Where(device => device.CategoryId.HasValue && !string.IsNullOrWhiteSpace(device.CategoryName))
            .GroupBy(device => device.CategoryId!.Value)
            .Select(group => new SelectableOption(
                group.Key.ToString(),
                $"{group.First().CategoryName} ({group.Count()})"));
    }

    private static void ApplyOptions(ObservableCollection<SelectableOption> collection, IEnumerable<SelectableOption> items, string allLabel)
    {
        collection.Clear();
        collection.Add(new SelectableOption(null, allLabel));
        foreach (var item in items.OrderBy(option => option.Label, StringComparer.OrdinalIgnoreCase))
        {
            collection.Add(item);
        }
    }
}

public class BatchObservableCollection<T> : ObservableCollection<T>
{
    private bool suppressNotifications;

    public void AddRange(IEnumerable<T> items)
    {
        suppressNotifications = true;
        try
        {
            foreach (var item in items)
            {
                Add(item);
            }
        }
        finally
        {
            suppressNotifications = false;
            OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    protected override void OnCollectionChanged(System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (!suppressNotifications)
        {
            base.OnCollectionChanged(e);
        }
    }
}
