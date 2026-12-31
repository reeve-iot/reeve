using System.ComponentModel;
using Reeve.Mobile.Controls;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Pages;

[QueryProperty(nameof(DeviceId), "deviceId")]
public partial class DeviceDetailPage : ContentPage
{
    private readonly IServiceScope scope;

    private readonly DeviceDetailViewModel viewModel;

    private readonly IReeveApiClient apiClient;

    private readonly DeviceList deviceList;

    private string? deviceId;
    private bool moveSubscribed;
    private IDisposable? immersive;
    private Window? hostWindow;

    public DeviceDetailPage(IReeveApiClient apiClient, DeviceList deviceList)
    {
        InitializeComponent();
        this.apiClient = apiClient;
        this.deviceList = deviceList;
        scope = ServiceProviderAccessor.Services.CreateScope();
        BindingContext = viewModel = scope.ServiceProvider.GetRequiredService<DeviceDetailViewModel>();
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    public string? DeviceId
    {
        get => deviceId;
        set
        {
            deviceId = Uri.UnescapeDataString(value ?? string.Empty);
            _ = LoadAsync();
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (hostWindow is null && Window is { } window)
        {
            hostWindow = window;
            window.ModalPopped += OnModalPopped;
        }

        if (!moveSubscribed)
        {
            moveSubscribed = true;
            viewModel.MoveToRoomRequested += OnMoveToRoomRequested;
        }

        await LoadAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();

        if (moveSubscribed)
        {
            moveSubscribed = false;
            viewModel.MoveToRoomRequested -= OnMoveToRoomRequested;
        }

        CameraSheet.Stop();

        viewModel.ResetConfirm();

        viewModel.Deactivate();
    }

    private void OnModalPopped(object? sender, ModalPoppedEventArgs e)
    {
        if (!ReferenceEquals(e.Modal, this) || hostWindow is null)
        {
            return;
        }

        hostWindow.ModalPopped -= OnModalPopped;
        hostWindow = null;
        viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        immersive?.Dispose();
        immersive = null;
        scope.Dispose();
    }

    protected override bool OnBackButtonPressed()
    {
        if (viewModel.IsCameraFullScreen)
        {
            viewModel.ExitCameraFullScreen();
            return true;
        }

        return base.OnBackButtonPressed();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not nameof(DeviceDetailViewModel.IsCameraFullScreen))
        {
            return;
        }

        var full = viewModel.IsCameraFullScreen;
        SheetCard.VerticalOptions = full ? LayoutOptions.Fill : LayoutOptions.End;
        SheetCard.MaximumHeightRequest = full ? double.PositiveInfinity : 720;
        SheetShape.CornerRadius = full ? new CornerRadius(0) : new CornerRadius(24, 24, 0, 0);
        if (full)
        {
            CardBody.SafeAreaEdges = SafeAreaEdges.None;
            SafeAreaEdges = SafeAreaEdges.None;
            immersive ??= ServiceProviderAccessor.GetRequiredService<IImmersiveMode>().Enter(this, viewModel.ExitCameraFullScreen);
        }
        else
        {
            CardBody.ClearValue(Microsoft.Maui.Controls.Layout.SafeAreaEdgesProperty);
            ClearValue(SafeAreaEdgesProperty);
            immersive?.Dispose();
            immersive = null;
        }
    }

    private async Task LoadAsync()
    {
        if (Guid.TryParse(deviceId, out var parsedId))
        {
            await viewModel.LoadAsync(parsedId);
        }
    }

    private void OnMoveToRoomRequested()
    {
        var host = ShellHostPage.Current;
        if (host is null || viewModel.Device is null)
        {
            return;
        }

        var moveViewModel = new MoveToRoomViewModel(apiClient, deviceList);
        moveViewModel.Initialize(viewModel.Device.Id, viewModel.Device.RoomId);
        moveViewModel.Closed = () => host.CloseSheet();
        _ = moveViewModel.LoadRoomsAsync();
        host.ShowSheet(new MoveToRoomSheet(moveViewModel));
    }
}
