using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Pages;

public partial class EcosystemsPage : ContentPage
{
    public EcosystemsPage(EcosystemsViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        SetSecureWindow(true);
        if (BindingContext is EcosystemsViewModel viewModel)
        {
            await viewModel.InitializeAsync();
        }
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        SetSecureWindow(false);
        if (BindingContext is EcosystemsViewModel viewModel)
        {
            viewModel.Deactivate();
        }
    }

    private static void SetSecureWindow(bool secure)
    {
#if ANDROID
        var window = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity?.Window;
        if (window is null)
        {
            return;
        }

        if (secure)
        {
            window.AddFlags(global::Android.Views.WindowManagerFlags.Secure);
        }
        else
        {
            window.ClearFlags(global::Android.Views.WindowManagerFlags.Secure);
        }
#endif
    }
}
