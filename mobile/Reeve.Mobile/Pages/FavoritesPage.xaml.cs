using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Pages;

public partial class FavoritesPage : ContentPage
{
    private readonly FavoritesViewModel viewModel;
    private bool initialized;

    public FavoritesPage(FavoritesViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = this.viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (initialized)
        {
            return;
        }

        initialized = true;
        await viewModel.InitializeAsync();
    }
}
