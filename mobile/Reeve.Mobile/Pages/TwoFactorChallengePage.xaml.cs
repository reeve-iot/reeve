using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Pages;

public partial class TwoFactorChallengePage : ContentPage
{
    public TwoFactorChallengePage(TwoFactorChallengeViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (BindingContext is TwoFactorChallengeViewModel viewModel)
        {
            viewModel.Initialize();
        }
    }

    protected override bool OnBackButtonPressed()
    {
        if (BindingContext is TwoFactorChallengeViewModel viewModel)
        {
            viewModel.CancelCommand.Execute(null);
            return true;
        }

        return base.OnBackButtonPressed();
    }
}
