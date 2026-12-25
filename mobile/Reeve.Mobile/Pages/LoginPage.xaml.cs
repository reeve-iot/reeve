using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Pages;

public partial class LoginPage : ContentPage
{
    private readonly LoginViewModel viewModel;
    private bool initialized;

    public LoginPage()
    {
        InitializeComponent();
        BindingContext = viewModel = ServiceProviderAccessor.GetRequiredService<LoginViewModel>();
    }

    private void OnPrivacyTapped(object? sender, TappedEventArgs e) => PrivacyPolicy.Open();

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
