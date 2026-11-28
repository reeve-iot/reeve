using Reeve.Mobile.Core.ViewModels.BabyMonitor;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Pages;

public partial class BabyMonitorReadinessPage : ContentPage
{
    private readonly BabyMonitorReadinessViewModel viewModel;
    private Window? watched;

    public BabyMonitorReadinessPage()
    {
        InitializeComponent();
        viewModel = ServiceProviderAccessor.GetRequiredService<BabyMonitorReadinessViewModel>();
        BindingContext = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        watched = Window;
        if (watched is not null)
        {
            watched.Activated += OnActivated;
        }

        await viewModel.AppearingAsync();
    }

    protected override void OnDisappearing()
    {
        if (watched is not null)
        {
            watched.Activated -= OnActivated;
            watched = null;
        }

        base.OnDisappearing();
    }

    private async void OnActivated(object? sender, EventArgs e) => await viewModel.RefreshAsync();

    private async void OnCloseTapped(object? sender, TappedEventArgs e) => await Navigation.PopModalAsync();
}
