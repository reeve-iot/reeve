using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Pages;

public partial class LocationPage : ContentPage
{
	public LocationPage(LocationViewModel viewModel)
	{
		InitializeComponent();
		BindingContext = viewModel;
	}

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (BindingContext is LocationViewModel viewModel)
        {
            await viewModel.RefreshAsync();
        }
    }
}
