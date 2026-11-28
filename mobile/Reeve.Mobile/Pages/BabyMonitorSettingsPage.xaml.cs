using Reeve.Mobile.Core.ViewModels.BabyMonitor;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Pages;

public partial class BabyMonitorSettingsPage : ContentPage
{
    private readonly BabyMonitorSettingsViewModel viewModel;

    public BabyMonitorSettingsPage()
    {
        InitializeComponent();
        viewModel = ServiceProviderAccessor.GetRequiredService<BabyMonitorSettingsViewModel>();
        BindingContext = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await viewModel.AppearingAsync();
    }

    protected override void OnDisappearing()
    {
        viewModel.EndVolumeEntry();
        base.OnDisappearing();
    }

    private void OnVolumeEntryCommit(object? sender, EventArgs e) => viewModel.EndVolumeEntry();

    private async void OnCloseTapped(object? sender, TappedEventArgs e) => await Navigation.PopModalAsync();
}
