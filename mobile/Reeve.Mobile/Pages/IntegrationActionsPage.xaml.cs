using Reeve.Mobile.Core.Services.ActionFlows;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Pages;

public partial class IntegrationActionsPage : ContentPage
{
    public IntegrationActionsPage(IntegrationActionsViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        SetSecureWindow(true);
        if (BindingContext is IntegrationActionsViewModel viewModel)
        {
            await viewModel.LoadAsync();
        }
    }

    protected override async void OnDisappearing()
    {
        base.OnDisappearing();
        SetSecureWindow(false);
        if (BindingContext is IntegrationActionsViewModel viewModel)
        {
            await viewModel.DeactivateAsync();
        }
    }

    private void OnEntryTapped(object? sender, TappedEventArgs e)
    {
        if (BindingContext is IntegrationActionsViewModel viewModel
            && (sender as BindableObject)?.BindingContext is ActionFlowEntry entry)
        {
            viewModel.RunCommand.Execute(entry);
        }
    }

    private void OnChoiceTapped(object? sender, TappedEventArgs e)
    {
        if (BindingContext is IntegrationActionsViewModel { Runner: { } runner }
            && (sender as BindableObject)?.BindingContext is ClientValueChoice choice
            && runner.Choices.IndexOf(choice) is var index and >= 0)
        {
            runner.PickCommand.Execute(index);
        }
    }

    private void OnCloseRunnerClicked(object? sender, EventArgs e)
    {
        if (BindingContext is IntegrationActionsViewModel viewModel)
        {
            viewModel.CloseRunnerCommand.Execute(null);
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
