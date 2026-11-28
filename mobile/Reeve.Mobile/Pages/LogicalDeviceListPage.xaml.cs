using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Pages;

public partial class LogicalDeviceListPage : ContentPage
{
    private readonly LogicalDevicesViewModel viewModel;

    public LogicalDeviceListPage()
    {
        InitializeComponent();
        BindingContext = viewModel = ServiceProviderAccessor.GetRequiredService<LogicalDevicesViewModel>();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await viewModel.RefreshCommand.ExecuteAsync(null);
    }
}
