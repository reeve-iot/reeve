using System.ComponentModel;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Pages;

public partial class OnboardingPage : ContentPage
{
    private readonly OnboardingViewModel viewModel;

    private readonly IReeveApiClient apiClient;

    private readonly DeviceList deviceList;

    private MoveToRoomViewModel? roomPicker;
    private Guid? roomPickerDeviceId;

    private bool left;

    public OnboardingPage(OnboardingViewModel viewModel, IReeveApiClient apiClient, DeviceList deviceList)
    {
        InitializeComponent();
        this.viewModel = viewModel;
        this.apiClient = apiClient;
        this.deviceList = deviceList;
        BindingContext = viewModel;

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        SyncSpine();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (!viewModel.IsChoosing)
        {
            return;
        }

        await viewModel.LoadOffersAsync();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(OnboardingViewModel.Step):
                SyncSpine();
                EnsureRoomPicker();
                break;

            case nameof(OnboardingViewModel.CorrelatedDeviceId):
                EnsureRoomPicker();
                break;
        }
    }

    private void SyncSpine() => Spine.Current = (int)viewModel.Step;

    private void EnsureRoomPicker()
    {
        if (viewModel.Step != OnboardingWizardStep.WhereItLives || viewModel.CorrelatedDeviceId is not { } deviceId)
        {
            return;
        }

        if (roomPicker is not null && roomPickerDeviceId == deviceId)
        {
            return;
        }

        var picker = new MoveToRoomViewModel(apiClient, deviceList);
        picker.Initialize(deviceId, currentRoomId: null);
        picker.Closed = OnRoomChosen;

        roomPicker = picker;
        roomPickerDeviceId = deviceId;
        RoomPickerHost.BindingContext = picker;

        _ = picker.LoadRoomsAsync();
    }

    private void OnRoomChosen()
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (viewModel.FinishCommand.CanExecute(null))
            {
                viewModel.FinishCommand.Execute(null);
            }
        });
    }

    private void OnCloseTapped(object? sender, TappedEventArgs e)
    {
        LeaveWizard();

        if (Navigation.ModalStack.Count > 0)
        {
            _ = Navigation.PopModalAsync();
        }
    }

    protected override bool OnBackButtonPressed()
    {
        LeaveWizard();
        return base.OnBackButtonPressed();
    }

    private void LeaveWizard()
    {
        if (left)
        {
            return;
        }

        left = true;

        viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _ = AbandonWizardAsync();
    }

    private async Task AbandonWizardAsync()
    {
        try
        {
            await viewModel.AbandonAsync();
        }
        catch (Exception)
        {
        }
    }

    private void OnDisclosureTapped(object? sender, TappedEventArgs e)
    {
        var expanded = !DisclosureBody.IsVisible;
        DisclosureBody.IsVisible = expanded;

        DisclosureChevron.Rotation = expanded ? 270 : 90;
    }
}
