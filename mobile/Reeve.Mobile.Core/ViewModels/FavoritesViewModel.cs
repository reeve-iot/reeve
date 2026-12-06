using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.ViewModels;

public sealed partial class FavoritesViewModel : ObservableObject, IDisposable
{
    private readonly IReeveApiClient apiClient;
    private readonly IAppNavigator navigator;
    private readonly IDeviceUpdatesClient updatesClient;
    private readonly IViewModeService viewModeService;
    private IReadOnlyList<TypedDeviceSummaryResponse> allDevices = [];
    private HashSet<Guid> favoriteDeviceIds = [];
    private bool initialized;

    public FavoritesViewModel(IReeveApiClient apiClient, IAppNavigator navigator, IDeviceUpdatesClient updatesClient, IViewModeService viewModeService)
    {
        this.apiClient = apiClient;
        this.navigator = navigator;
        this.updatesClient = updatesClient;
        this.viewModeService = viewModeService;

        updatesClient.DeviceStateChanged += OnDeviceStateChanged;
        updatesClient.DeviceAvailabilityChanged += OnDeviceAvailabilityChanged;
        updatesClient.ListRefreshDue += OnListRefreshDue;
    }

    public void Dispose()
    {
        updatesClient.DeviceStateChanged -= OnDeviceStateChanged;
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
    public partial string StatusMessage { get; set; } = string.Empty;
    public BatchObservableCollection<TypedDeviceSummaryResponse> FavoriteDevices { get; } = [];

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (initialized)
        {
            return;
        }

        initialized = true;
        await updatesClient.StartAsync(cancellationToken);
        await RefreshAsync(cancellationToken);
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
        try
        {
            var preferencesTask = apiClient.GetMyPreferencesAsync(cancellationToken);
            var devicesTask = apiClient.GetDevicesAsync(cancellationToken);

            await Task.WhenAll(preferencesTask, devicesTask);

            favoriteDeviceIds = preferencesTask.Result.FavoriteDeviceIds
                .Where(static id => id != Guid.Empty)
                .ToHashSet();

            viewModeService.Observe(preferencesTask.Result.CustomProperties);
            var mode = viewModeService.Current;

            allDevices = devicesTask.Result
                .Where(device => device.EffectiveAccess.CanView && DeviceVisibility.IsShown(device, mode))
                .OrderBy(device => device.RoomName)
                .ThenBy(device => device.FriendlyName, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            ApplyFavorites();
        }
        catch (Exception exception)
        {
            FavoriteDevices.Clear();
            StatusMessage = exception.Message;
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

    [RelayCommand]
    private Task AddDeviceAsync()
    {
        return navigator.GoToOnboardingAsync();
    }

    private void OnDeviceStateChanged(DeviceStateChangedEvent e)
    {
        if (!favoriteDeviceIds.Contains(e.DeviceId))
        {
            return;
        }

        UpdateFavoriteDevice(e.DeviceId, device => device with
        {
            CanonicalState = e.CanonicalState,
            AvailabilityDescriptor = e.AvailabilityDescriptor,
            CapturedAtUtc = e.CapturedAtUtc,
            LastSeenAtUtc = e.LastSeenAtUtc,
            Freshness = e.Freshness,
        });
    }

    private void OnDeviceAvailabilityChanged(DeviceAvailabilityChangedEvent e)
    {
        if (!favoriteDeviceIds.Contains(e.DeviceId))
        {
            return;
        }

        UpdateFavoriteDevice(e.DeviceId, device => device with
        {
            Availability = e.Availability,
            CapturedAtUtc = e.UpdatedAtUtc,
        });
    }

    private void UpdateFavoriteDevice(Guid deviceId, Func<TypedDeviceSummaryResponse, TypedDeviceSummaryResponse> update)
    {
        var list = allDevices.ToList();
        var index = list.FindIndex(device => device.Id == deviceId);
        if (index < 0)
        {
            return;
        }

        list[index] = update(list[index]);
        allDevices = list;
        ApplyFavorites();
    }

    private void ApplyFavorites()
    {
        var favorites = allDevices
            .Where(device => favoriteDeviceIds.Contains(device.Id))
            .ToArray();

        FavoriteDevices.Clear();
        FavoriteDevices.AddRange(favorites);

        if (favoriteDeviceIds.Count == 0)
        {
            StatusMessage = "No favorite devices selected.";
            return;
        }

        StatusMessage = favorites.Length == 0
            ? "No favorite devices are currently accessible."
            : $"Showing {favorites.Length} favorite devices.";
    }
}
