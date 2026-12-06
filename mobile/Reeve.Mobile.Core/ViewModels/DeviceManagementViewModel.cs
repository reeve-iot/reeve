using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public partial class DeviceManagementViewModel(
    IReeveApiClient apiClient,
    IDialogService dialogService,
    IAppNavigator navigator,
    IOnboardingHandlerRegistry onboardingRegistry) : ObservableObject
{
    [ObservableProperty]
    public partial bool IsBusy { get; set; }
    public ObservableCollection<TypedDeviceSummaryResponse> Devices { get; } = [];

    [RelayCommand]
    public Task StartOnboardingAsync()
    {
        return navigator.GoToOnboardingAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy) return;

        IsBusy = true;
        try
        {
            await LoadDevicesAsync(cancellationToken);

            await ResumePendingOnboardingAsync(cancellationToken);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ResumePendingOnboardingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await onboardingRegistry.ResumeAllPendingAsync(cancellationToken);
        }
        catch
        {
        }
    }

    private async Task LoadDevicesAsync(CancellationToken cancellationToken = default)
    {
        var result = await apiClient.GetDevicesAsync(cancellationToken);
        Devices.Clear();
        foreach (var item in result)
        {
            Devices.Add(item);
        }
    }

    [RelayCommand]
    public async Task RenameDeviceAsync(TypedDeviceSummaryResponse device)
    {
        var newName = await dialogService.DisplayPromptAsync(
            "Rename Device",
            $"Enter new name for {device.FriendlyName}",
            initialValue: device.FriendlyName);

        if (string.IsNullOrWhiteSpace(newName) || newName == device.FriendlyName)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await apiClient.UpdateDeviceMetadataAsync(device.Id, new UpdateDeviceMetadataRequest(newName));
            await LoadDevicesAsync();
        }
        catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
        {
            await WriteOutcomeHandler.TryHandleAsync(exception,
                message => _ = dialogService.DisplayAlertAsync("Notice", message, "OK"),
                () => LoadDevicesAsync());
        }
        catch (Exception ex)
        {
            await dialogService.DisplayAlertAsync("Error", $"Failed to rename device: {ex.Message}", "OK");
        }
        finally
        {
            IsBusy = false;
        }
    }
}
