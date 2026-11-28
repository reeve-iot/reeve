using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Pages;

public partial class DeviceManagementPage : ContentPage
{
	public DeviceManagementPage(DeviceManagementViewModel viewModel)
	{
		InitializeComponent();
		BindingContext = viewModel;
	}

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (BindingContext is DeviceManagementViewModel viewModel)
        {
            await viewModel.RefreshAsync();
        }
    }
}
