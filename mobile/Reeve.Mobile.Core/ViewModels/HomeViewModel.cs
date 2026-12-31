using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    private readonly IOfflineCacheStore offlineCacheStore;
    private readonly IAppNavigator navigator;
    private readonly IDeviceUpdatesClient updatesClient;
    private readonly IOnboardingHandlerRegistry? onboardingRegistry;
    private readonly DevicesFilterState? devicesFilterState;
    private readonly IViewModeService viewModeService;
    private ViewMode listMode = ViewMode.Basic;
    private IReadOnlyList<TypedDeviceSummaryResponse> allDevices = [];
    private bool initialized;
    private CancellationTokenSource? searchDebounce;
    private readonly TileToggleRunner toggleRunner;

    public HomeViewModel(IReeveApiClient apiClient, IOfflineCacheStore offlineCacheStore, IAppNavigator navigator, IDeviceUpdatesClient updatesClient, IViewModeService viewModeService, IOnboardingHandlerRegistry? onboardingRegistry = null, DevicesFilterState? devicesFilterState = null)
    {
        this.apiClient = apiClient;
        this.offlineCacheStore = offlineCacheStore;
        this.navigator = navigator;
        this.updatesClient = updatesClient;
        this.onboardingRegistry = onboardingRegistry;
        this.devicesFilterState = devicesFilterState;
        this.viewModeService = viewModeService;
        toggleRunner = new TileToggleRunner(apiClient, id => allDevices.FirstOrDefault(d => d.Id == id), UpdateDevice, notice => ToggleNotice = notice);
        RoomOptions.Add(new SelectableOption(null, "All rooms"));
        CategoryOptions.Add(new SelectableOption(null, "All categories"));

        updatesClient.DeviceStateChanged += OnDeviceStateChanged;
        updatesClient.DeviceDefinitionChanged += OnDeviceDefinitionChanged;
        updatesClient.DeviceAvailabilityChanged += OnDeviceAvailabilityChanged;
        updatesClient.ListRefreshDue += OnListRefreshDue;
    }

    public void Dispose()
    {
        updatesClient.DeviceStateChanged -= OnDeviceStateChanged;
        updatesClient.DeviceDefinitionChanged -= OnDeviceDefinitionChanged;
        updatesClient.DeviceAvailabilityChanged -= OnDeviceAvailabilityChanged;
        updatesClient.ListRefreshDue -= OnListRefreshDue;
    }

    private void OnListRefreshDue()
    {
        if (initialized)
        {
            _ = RefreshAsync(CancellationToken.None);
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

    public IReadOnlyList<TypedDeviceSummaryResponse> AllDevices => allDevices;

    public IReadOnlyList<RoomResponse> Rooms { get; private set; } = [];

    public ViewMode ViewMode => listMode;

    private int RoomDeviceCount(RoomResponse room) => allDevices.Count(device => device.RoomId == room.Id);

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
        await RefreshAsync(cancellationToken);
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

    private void OnDeviceStateChanged(DeviceStateChangedEvent e)
    {
        var device = allDevices.FirstOrDefault(d => d.Id == e.DeviceId);
        if (device is not null)
        {
            UpdateDevice(DeviceSummaryPatch.Apply(device, e));
        }
    }

    private void OnDeviceDefinitionChanged(DeviceDefinitionChangedEvent e)
    {
        var device = allDevices.FirstOrDefault(d => d.Id == e.DeviceId);
        if (device is not null)
        {
            UpdateDevice(DeviceSummaryPatch.Apply(device, e));
        }
    }

    private void OnDeviceAvailabilityChanged(DeviceAvailabilityChangedEvent e)
    {
        var device = allDevices.FirstOrDefault(d => d.Id == e.DeviceId);
        if (device is not null)
        {
            UpdateDevice(DeviceSummaryPatch.Apply(device, e));
        }
    }

    private void UpdateDevice(TypedDeviceSummaryResponse updated)
    {
        var list = allDevices.ToList();
        var index = list.FindIndex(d => d.Id == updated.Id);
        if (index < 0)
        {
            return;
        }

        list[index] = updated;
        allDevices = list;

        var visibleIndex = IndexOfVisible(updated.Id);
        var passesFilter = PassesFilter(updated);
        if (visibleIndex >= 0 && passesFilter)
        {
            VisibleDevices[visibleIndex] = updated;
        }
        else if ((visibleIndex >= 0) != passesFilter)
        {
            ApplyFilters();
        }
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

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = string.Empty;
        ToggleNotice = string.Empty;
        Task<ViewMode> viewModeTask = Task.FromResult(listMode);

        try
        {
            var devicesTask = InvokeAsync(() => apiClient.GetDevicesAsync(cancellationToken));
            var roomsTask = InvokeAsync(() => apiClient.GetRoomsAsync(cancellationToken));
            viewModeTask = viewModeService.RefreshAsync(cancellationToken);

            IReadOnlyCollection<TypedDeviceSummaryResponse> devices;
            try
            {
                devices = await devicesTask;
            }
            catch
            {
                await ObserveAsync(roomsTask);
                throw;
            }

            IReadOnlyCollection<RoomResponse> rooms;
            var roomsForbidden = false;
            try
            {
                rooms = await roomsTask;
            }
            catch (ApiException apiException) when (apiException.StatusCode == (int)HttpStatusCode.Forbidden)
            {
                rooms = [];
                roomsForbidden = true;
            }

            listMode = await viewModeTask;
            allDevices = Visible(devices).OrderBy(device => device.RoomName)
                .ThenBy(device => device.FriendlyName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Rooms = rooms as IReadOnlyList<RoomResponse> ?? rooms.ToArray();

            var roomOptions = roomsForbidden
                ? BuildRoomOptionsFromDevices(allDevices)
                : rooms.Select(room => new SelectableOption(room.Id.ToString(), $"{room.Name} ({RoomDeviceCount(room)})"));
            ApplyOptions(RoomOptions, roomOptions, "All rooms");
            ApplyOptions(CategoryOptions, BuildCategoryOptions(allDevices), "All categories");
            ApplyFilters();

            IsUsingOfflineData = false;
            StatusMessage = $"Loaded {allDevices.Count} devices from the server.";
            await offlineCacheStore.SaveDashboardAsync(new DashboardSnapshot(rooms, devices, DateTimeOffset.UtcNow), cancellationToken);
            await offlineCacheStore.PruneDeviceCacheAsync(devices.Select(device => device.Id).ToArray(), cancellationToken);

            await ResumePendingOnboardingAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            await ObserveAsync(viewModeTask);
            if (viewModeTask.IsCompletedSuccessfully)
            {
                listMode = viewModeTask.Result;
            }

            var cached = await offlineCacheStore.LoadDashboardAsync(cancellationToken);
            if (cached is null)
            {
                VisibleDevices.Clear();
                StatusMessage = exception.Message;
            }
            else
            {
                allDevices = Visible(cached.Devices).OrderBy(device => device.RoomName)
                    .ThenBy(device => device.FriendlyName, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                Rooms = cached.Rooms as IReadOnlyList<RoomResponse> ?? cached.Rooms.ToArray();
                ApplyOptions(RoomOptions, cached.Rooms.Select(room => new SelectableOption(room.Id.ToString(), $"{room.Name} ({RoomDeviceCount(room)})")), "All rooms");
                ApplyOptions(CategoryOptions, BuildCategoryOptions(allDevices), "All categories");
                ApplyFilters();
                IsUsingOfflineData = true;
                StatusMessage = $"Showing cached data from {cached.CapturedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)}.";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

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
        var filtered = allDevices.Where(PassesFilter).ToArray();
        VisibleDevices.Clear();
        VisibleDevices.AddRange(filtered);

        if (allDevices.Count > 0)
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
