using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Pages;

public partial class ChangePasswordPage : ContentPage
{
    private readonly ChangePasswordViewModel viewModel;

    public ChangePasswordPage()
    {
        InitializeComponent();
        BindingContext = viewModel = ServiceProviderAccessor.GetRequiredService<ChangePasswordViewModel>();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        viewModel.Initialize();
    }
}
