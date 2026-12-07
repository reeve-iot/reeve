using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.ViewModels;

public partial class LogicalDevicesViewModel : ObservableObject
{
    private readonly IReeveApiClient apiClient;
    private readonly IAppNavigator navigator;

    public LogicalDevicesViewModel(IReeveApiClient apiClient, IAppNavigator navigator)
    {
        this.apiClient = apiClient;
        this.navigator = navigator;
    }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;
    public ObservableCollection<LogicalDeviceDto> LogicalDevices { get; } = [];

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsBusy) return;

        IsBusy = true;
        StatusMessage = string.Empty;

        try
        {
            const int pageSize = 200;
            var all = new List<LogicalDeviceDto>();
            var pageIndex = 0;
            PagedResult<LogicalDeviceDto> result;
            do
            {
                result = await apiClient.GetLogicalDevicesAsync(pageIndex, pageSize, CancellationToken.None);
                all.AddRange(result.Items);
                pageIndex++;
            }
            while (all.Count < result.TotalCount && result.Items.Count > 0);

            LogicalDevices.Clear();
            foreach (var device in all.OrderBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase))
            {
                LogicalDevices.Add(device);
            }

            StatusMessage = $"Loaded {all.Count} logical devices.";
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task OpenLogicalDeviceAsync(LogicalDeviceDto? device)
    {
        return device is null ? Task.CompletedTask : navigator.GoToLogicalDeviceAsync(device.Id);
    }
}

public partial class LogicalDeviceDetailViewModel : ObservableObject
{
    private readonly IReeveApiClient apiClient;
    private readonly IAppNavigator navigator;

    public LogicalDeviceDetailViewModel(IReeveApiClient apiClient, IAppNavigator navigator)
    {
        this.apiClient = apiClient;
        this.navigator = navigator;
    }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial LogicalDeviceDto? Device { get; set; }
    public ObservableCollection<DeviceSourceDto> Sources { get; } = [];

    public async Task LoadAsync(Guid logicalDeviceId, CancellationToken cancellationToken = default)
    {
        if (IsBusy) return;

        IsBusy = true;
        StatusMessage = string.Empty;

        try
        {
            Device = await apiClient.GetLogicalDeviceAsync(logicalDeviceId, cancellationToken);
            Sources.Clear();
            if (Device is not null)
            {
                foreach (var source in Device.Sources.OrderBy(s => s.Priority))
                {
                    Sources.Add(source);
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task GoBackAsync()
    {
        return navigator.GoBackAsync();
    }
}
