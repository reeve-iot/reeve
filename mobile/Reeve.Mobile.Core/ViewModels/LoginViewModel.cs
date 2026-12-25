using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public enum LoginStep
{
    Address,

    Credentials
}

public enum LoginScreenEntry
{
    SessionEnded,

    Reasserted
}

public partial class LoginViewModel : ObservableObject
{
    private readonly ISessionService sessionService;
    private readonly IAppNavigator navigator;
    private readonly IBootstrapPasswordFlowState bootstrapPasswordFlowState;
    private readonly TwoFactorChallengeState twoFactorChallengeState;

    private readonly ChallengeBinding challengeBinding;
    private readonly ILocalNetworkAccess? localNetworkAccess;

    public LoginViewModel(
        ISessionService sessionService,
        IAppNavigator navigator,
        IBootstrapPasswordFlowState bootstrapPasswordFlowState,
        TwoFactorChallengeState twoFactorChallengeState,
        ChallengeBinding challengeBinding,
        ILocalNetworkAccess? localNetworkAccess = null)
    {
        this.sessionService = sessionService;
        this.navigator = navigator;
        this.bootstrapPasswordFlowState = bootstrapPasswordFlowState;
        this.twoFactorChallengeState = twoFactorChallengeState;
        this.challengeBinding = challengeBinding;
        this.localNetworkAccess = localNetworkAccess;
        ServerBaseUrl = string.Empty;
    }

    private static string ConfiguredAddressOrEmpty(string baseUrl) =>
        string.Equals(baseUrl, ApiServerDefaults.DefaultBaseUrl, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : baseUrl;

    public const string MissingChallengeTokenMessage =
        "This account needs a second factor, but the server did not send anything to verify. Try signing in again.";

    public const string BindingUnavailableMessage =
        "This app could not start a secure sign-in. Update the app and try again.";

    private const string BindingVerifierRequiredDetail = "binding_verifier_required";

    public const string NoSignInMethodMessage =
        "This server is not accepting sign-ins yet: local sign-in is switched off and no identity provider is "
        + "configured. Ask your administrator to enable one.";

    public const string OidcAlternativeCaption = "Or sign in with";

    public const string OidcOnlyCaption = "Sign in with";

    public const string ExternalSignInCancelledMessage = "External sign-in was cancelled.";

    public const string ServerTimedOutMessage =
        "The server did not answer in time. Check your connection and try again.";

    public const string LoginOptionsFailedMessage = "Could not reach that server.";

    public const string LoginOptionsTimedOutMessage =
        "That server did not answer in time. Check the address and your connection, then try again.";

    public const string LocalNetworkBlockedMessage =
        "If the server is on your home network, allow Reeve to use nearby devices in this phone's app settings.";

    [ObservableProperty]
    public partial string ServerBaseUrl { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAddressStep))]
    [NotifyPropertyChangedFor(nameof(IsCredentialsStep))]
    [NotifyPropertyChangedFor(nameof(ShowCredentialForm))]
    [NotifyPropertyChangedFor(nameof(ShowOidcProviders))]
    [NotifyPropertyChangedFor(nameof(ShowUnavailableNotice))]
    public partial LoginStep Step { get; set; } = LoginStep.Address;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCredentialForm))]
    public partial bool LocalLoginEnabled { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUnavailableNotice))]
    public partial string UnavailableMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOidcProviders))]
    public partial string OidcCaption { get; set; } = string.Empty;

    public bool IsAddressStep => Step == LoginStep.Address;

    public bool IsCredentialsStep => Step == LoginStep.Credentials;

    public bool ShowCredentialForm => Step == LoginStep.Credentials && LocalLoginEnabled;

    public bool ShowOidcProviders => Step == LoginStep.Credentials && OidcCaption.Length > 0;

    public bool ShowUnavailableNotice => Step == LoginStep.Credentials && UnavailableMessage.Length > 0;

    [ObservableProperty]
    public partial string UserName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Password { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string HelperMessage { get; set; } = string.Empty;
    public ObservableCollection<OidcProviderSummaryResponse> OidcProviders { get; } = [];

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        EnterAsync(LoginScreenEntry.SessionEnded, cancellationToken);

    public Task EnterAsync(LoginScreenEntry entry, CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;

        if (entry == LoginScreenEntry.Reasserted)
        {
            return Task.CompletedTask;
        }

        twoFactorChallengeState.Clear();
        challengeBinding.Clear();

        ServerBaseUrl = ConfiguredAddressOrEmpty(sessionService.BaseUrl);
        Step = LoginStep.Address;

        LocalLoginEnabled = true;
        OidcProviders.Clear();
        OidcCaption = string.Empty;
        UnavailableMessage = string.Empty;
        HelperMessage = string.Empty;
        ErrorMessage = string.Empty;
        Password = string.Empty;

        UserName = string.Empty;

        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task ContinueAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ErrorMessage = string.Empty;
        HelperMessage = string.Empty;
        UnavailableMessage = string.Empty;
        OidcCaption = string.Empty;
        IsBusy = true;

        try
        {
            await sessionService.SetBaseUrlAsync(ServerBaseUrl);

            if (localNetworkAccess is not null)
            {
                await localNetworkAccess.EnsureAsync(sessionService.BaseUrl, CancellationToken.None);
            }

            var options = await sessionService.GetLoginOptionsAsync();

            LocalLoginEnabled = options.LocalLoginEnabled;
            OidcProviders.Clear();
            foreach (var provider in options.OidcProviders.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            {
                OidcProviders.Add(provider);
            }

            OidcCaption = OidcProviders.Count == 0
                ? string.Empty
                : options.LocalLoginEnabled ? OidcAlternativeCaption : OidcOnlyCaption;

            UnavailableMessage = options.LocalLoginEnabled || OidcProviders.Count > 0
                ? string.Empty
                : NoSignInMethodMessage;

            HelperMessage = $"Signing in to {sessionService.BaseUrl}";

            Step = LoginStep.Credentials;
        }
        catch (ArgumentException exception)
        {
            ErrorMessage = exception.Message;
        }
        catch (TaskCanceledException exception) when (exception.InnerException is TimeoutException)
        {
            ErrorMessage = await WithLocalNetworkHintAsync(LoginOptionsTimedOutMessage);
        }
        catch (Exception exception)
        {
            ErrorMessage = await WithLocalNetworkHintAsync($"{LoginOptionsFailedMessage} {exception.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<string> WithLocalNetworkHintAsync(string message) =>
        localNetworkAccess is null || await localNetworkAccess.IsGrantedAsync()
            ? message
            : $"{message} {LocalNetworkBlockedMessage}";

    [RelayCommand]
    private void BackToAddress()
    {
        Step = LoginStep.Address;
        Password = string.Empty;
        ErrorMessage = string.Empty;
        HelperMessage = string.Empty;
        UnavailableMessage = string.Empty;
        OidcCaption = string.Empty;
        LocalLoginEnabled = true;
        OidcProviders.Clear();
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        if (IsBusy || Step != LoginStep.Credentials)
        {
            return;
        }

        ErrorMessage = string.Empty;
        IsBusy = true;

        try
        {
            await sessionService.SetBaseUrlAsync(ServerBaseUrl);
            await HandleLoginResponseAsync(await sessionService.LoginAsync(UserName.Trim(), Password));
        }
        catch (TaskCanceledException exception) when (exception.InnerException is TimeoutException)
        {
            ErrorMessage = ServerTimedOutMessage;
        }
        catch (ApiException exception)
        {
            ErrorMessage = DescribeApiFailure(exception);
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

    [RelayCommand]
    private async Task SignInWithOidcAsync(OidcProviderSummaryResponse? provider)
    {
        if (provider is null || IsBusy || Step != LoginStep.Credentials)
        {
            return;
        }

        ErrorMessage = string.Empty;
        IsBusy = true;

        try
        {
            await sessionService.SetBaseUrlAsync(ServerBaseUrl);
            await HandleLoginResponseAsync(await sessionService.SignInWithOidcAsync(provider.Id));
        }
        catch (TaskCanceledException exception) when (exception.InnerException is TimeoutException)
        {
            ErrorMessage = ServerTimedOutMessage;
        }
        catch (OperationCanceledException)
        {
            ErrorMessage = ExternalSignInCancelledMessage;
        }
        catch (ApiException exception)
        {
            ErrorMessage = DescribeApiFailure(exception);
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

    private async Task HandleLoginResponseAsync(LoginClientResponse response)
    {
        if (response.RequiresPasswordChange)
        {
            bootstrapPasswordFlowState.Begin(Password);
            await navigator.GoToChangePasswordAsync();
            return;
        }

        if (response.Requires2Fa)
        {
            if (string.IsNullOrWhiteSpace(response.ChallengeToken))
            {
                ErrorMessage = MissingChallengeTokenMessage;
                return;
            }

            twoFactorChallengeState.Begin(response.ChallengeToken, response.AvailableMethods);

            Password = string.Empty;
            await navigator.GoToTwoFactorChallengeAsync();
            return;
        }

        Password = string.Empty;
        await navigator.GoToHomeAsync();

        if (response.LowBackupCodes)
        {
            await navigator.GoToBackupCodesLowAsync();
        }
    }

    private static string DescribeApiFailure(ApiException exception) =>
        string.Equals(exception.Message, BindingVerifierRequiredDetail, StringComparison.Ordinal)
            ? BindingUnavailableMessage
            : exception.Message;
}
