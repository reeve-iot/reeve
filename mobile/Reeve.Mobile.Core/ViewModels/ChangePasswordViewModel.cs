using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public partial class ChangePasswordViewModel : ObservableObject
{
    private readonly ISessionService sessionService;
    private readonly IAppNavigator navigator;
    private readonly IBootstrapPasswordFlowState bootstrapPasswordFlowState;

    public ChangePasswordViewModel(
        ISessionService sessionService,
        IAppNavigator navigator,
        IBootstrapPasswordFlowState bootstrapPasswordFlowState)
    {
        this.sessionService = sessionService;
        this.navigator = navigator;
        this.bootstrapPasswordFlowState = bootstrapPasswordFlowState;
    }

    [ObservableProperty]
    public partial string CurrentPassword { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewPassword { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConfirmPassword { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public void Initialize()
    {
        CurrentPassword = bootstrapPasswordFlowState.CurrentPassword ?? string.Empty;
    }

    [RelayCommand]
    private async Task SubmitAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ErrorMessage = string.Empty;
        if (!bootstrapPasswordFlowState.IsPending)
        {
            ErrorMessage = "The password change session expired. Sign in again.";
            return;
        }

        if (string.IsNullOrWhiteSpace(NewPassword))
        {
            ErrorMessage = "Enter a new password.";
            return;
        }

        if (!string.Equals(NewPassword, ConfirmPassword, StringComparison.Ordinal))
        {
            ErrorMessage = "The new password and confirmation must match.";
            return;
        }

        IsBusy = true;
        try
        {
            await sessionService.ChangeBootstrapPasswordAsync(
                CurrentPassword,
                NewPassword);

            bootstrapPasswordFlowState.Clear();
            ConfirmPassword = string.Empty;
            NewPassword = string.Empty;
            CurrentPassword = string.Empty;
            await navigator.GoToHomeAsync();
        }
        catch (WriteUnconfirmedException)
        {
            bootstrapPasswordFlowState.Clear();
            CurrentPassword = string.Empty;
            NewPassword = string.Empty;
            ConfirmPassword = string.Empty;
            await navigator.GoToLoginAsync();
        }
        catch (WriteRefusedException exception)
        {
            ErrorMessage = exception.Message;
        }
        catch (ApiException exception)
        {
            ErrorMessage = exception.Message;
        }
        catch (Exception exception)
        {
            ErrorMessage = exception.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
