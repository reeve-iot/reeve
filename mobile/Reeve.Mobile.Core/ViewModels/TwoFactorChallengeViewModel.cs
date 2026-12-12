using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public partial class TwoFactorChallengeViewModel : ObservableObject
{
    public const int TotpCodeLength = 6;

    public const int BackupCodeMaxLength = 11;

    public const string Headline = "Two-factor authentication";
    public const string ChooserPrompt = "How do you want to verify this sign-in?";
    public const string TotpOptionLabel = "Use your authenticator app";
    public const string BackupCodeOptionLabel = "Use a backup code";
    public const string TotpPrompt = "Enter the 6-digit code from your authenticator app.";
    public const string BackupCodePrompt = "Enter one of the backup codes you saved.";
    public const string TotpFieldLabel = "Authenticator code";
    public const string BackupCodeFieldLabel = "Backup code";
    public const string TotpPlaceholder = "000000";
    public const string BackupCodePlaceholder = "XXXXX-XXXXX";
    public const string VerifyActionLabel = "Verify";
    public const string VerifyingActionLabel = "Verifying…";
    public const string CancelActionLabel = "Back to sign in";
    public const string UseBackupCodeActionLabel = "Use a backup code instead";
    public const string UseTotpActionLabel = "Use your authenticator app instead";

    public const string UsePasskeyActionLabel = "Use a passkey";

    public const string UsePasskeyHint = "Sign in with your fingerprint, face or screen lock";

    public const string TotpIncompleteMessage = "Enter all six digits.";
    public const string BackupCodeRequiredMessage = "Enter a backup code.";
    public const string WrongCodeMessage = "That code is not right. Check the app and try again.";
    public const string UnknownBackupCodeMessage = "That backup code is unknown or has already been used.";
    public const string VerificationFailedMessage = "The code could not be verified. Try again.";
    public const string UnreachableMessage = "The server could not be reached. Check the connection and try again.";
    public const string ExpiredMessage = "This sign-in request expired before it was verified. Sign in again.";
    public const string RateLimitedMessage = "Too many attempts on this sign-in request. Sign in again.";
    public const string MissingChallengeMessage = "This sign-in request is no longer available. Sign in again.";

    public const string UnsupportedMethodMessage =
        "This account's second factor cannot be completed on this phone. Sign in from the web app.";

    private const string ChallengeExpiredDetail = "challenge_expired";
    private const string RateLimitedDetail = "rate_limited";
    private const string WrongCodeDetail = "wrong_code";
    private const string UnknownBackupCodeDetail = "unknown_or_used_backup_code";
    private const int TooManyRequestsStatusCode = 429;

    private readonly ISessionService sessionService;
    private readonly IAppNavigator navigator;
    private readonly TwoFactorChallengeState challengeState;

    private readonly IBootstrapPasswordFlowState bootstrapPasswordFlowState;

    private readonly ChallengeBinding challengeBinding;

    private readonly PasskeyLoginCoordinator? passkeyLogin;

    private bool initialized;

    private bool verificationInFlight;
    private bool cancelPending;
    private bool hasLeft;

    public TwoFactorChallengeViewModel(
        ISessionService sessionService,
        IAppNavigator navigator,
        TwoFactorChallengeState challengeState,
        ChallengeBinding challengeBinding,
        IBootstrapPasswordFlowState bootstrapPasswordFlowState,
        PasskeyLoginCoordinator? passkeyLogin = null)
    {
        this.sessionService = sessionService;
        this.navigator = navigator;
        this.challengeState = challengeState;
        this.challengeBinding = challengeBinding;
        this.bootstrapPasswordFlowState = bootstrapPasswordFlowState;
        this.passkeyLogin = passkeyLogin;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsCodeEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsTotpEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsBackupCodeEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsMethodSwitch))]
    [NotifyPropertyChangedFor(nameof(Prompt))]
    public partial bool ShowsMethodChooser { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsCodeEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsTotpEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsBackupCodeEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsMethodSwitch))]
    [NotifyPropertyChangedFor(nameof(CanUsePasskey))]
    [NotifyPropertyChangedFor(nameof(Prompt))]
    public partial bool IsSpent { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsTotpEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsBackupCodeEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsMethodSwitch))]
    [NotifyPropertyChangedFor(nameof(MethodSwitchLabel))]
    [NotifyPropertyChangedFor(nameof(Prompt))]
    public partial bool IsBackupCodeMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsMethodSwitch))]
    [NotifyPropertyChangedFor(nameof(ShowsCodeEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsTotpEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsBackupCodeEntry))]
    public partial bool OffersTotp { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsMethodSwitch))]
    [NotifyPropertyChangedFor(nameof(ShowsCodeEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsTotpEntry))]
    [NotifyPropertyChangedFor(nameof(ShowsBackupCodeEntry))]
    public partial bool OffersBackupCode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUsePasskey))]
    public partial bool OffersPasskey { get; set; }

    [ObservableProperty]
    public partial string TotpCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string BackupCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public bool ShowsCodeEntry => !ShowsMethodChooser && !IsSpent && (OffersTotp || OffersBackupCode);

    public bool CanUsePasskey => OffersPasskey && !IsSpent;

    public bool ShowsTotpEntry => ShowsCodeEntry && !IsBackupCodeMode;

    public bool ShowsBackupCodeEntry => ShowsCodeEntry && IsBackupCodeMode;

    public bool ShowsMethodSwitch => ShowsCodeEntry && (IsBackupCodeMode ? OffersTotp : OffersBackupCode);

    public string MethodSwitchLabel => IsBackupCodeMode ? UseTotpActionLabel : UseBackupCodeActionLabel;

    public string Prompt => IsSpent
        ? string.Empty
        : ShowsMethodChooser
            ? ChooserPrompt
            : IsBackupCodeMode
                ? BackupCodePrompt
                : TotpPrompt;

    public void Initialize()
    {
        if (initialized)
        {
            return;
        }

        initialized = true;

        if (!challengeState.IsPending || string.IsNullOrWhiteSpace(challengeState.ChallengeToken))
        {
            MarkSpent(MissingChallengeMessage);
            return;
        }

        var methods = challengeState.AvailableMethods;
        OffersTotp = methods.Contains(TwoFactorChallengeState.TotpMethod, StringComparer.Ordinal);
        OffersBackupCode = methods.Contains(TwoFactorChallengeState.BackupCodeMethod, StringComparer.Ordinal);

        OffersPasskey = passkeyLogin is not null
            && methods.Contains(TwoFactorChallengeState.WebAuthnMethod, StringComparer.Ordinal);

        if (!OffersTotp && !OffersBackupCode && !OffersPasskey)
        {
            MarkSpent(UnsupportedMethodMessage);
            return;
        }

        IsBackupCodeMode = !OffersTotp;

        ShowsMethodChooser = OffersTotp && OffersBackupCode;
    }

    [RelayCommand]
    private void ChooseTotp() => ChooseMethod(useBackupCode: false);

    [RelayCommand]
    private void ChooseBackupCode() => ChooseMethod(useBackupCode: true);

    [RelayCommand]
    private void SwitchMethod()
    {
        if (IsSpent)
        {
            return;
        }

        ChooseMethod(useBackupCode: !IsBackupCodeMode);
    }

    [RelayCommand]
    private async Task UsePasskeyAsync()
    {
        if (passkeyLogin is null || IsBusy || IsSpent)
        {
            return;
        }

        var token = challengeState.ChallengeToken;
        if (!challengeState.IsPending || string.IsNullOrWhiteSpace(token))
        {
            MarkSpent(MissingChallengeMessage);
            return;
        }

        ErrorMessage = string.Empty;
        IsBusy = true;
        verificationInFlight = true;
        try
        {
            var result = await passkeyLogin.SignInAsync(token);
            switch (result.Status)
            {
                case PasskeyLoginStatus.SignedIn:
                    challengeState.Clear();
                    await LeaveAsync(navigator.GoToHomeAsync);

                    await WarnIfBackupCodesAreLowAsync(result.LowBackupCodes);
                    return;

                case PasskeyLoginStatus.PasswordChangeRequired:
                    MarkSpent(string.Empty);
                    bootstrapPasswordFlowState.Begin(string.Empty);
                    await LeaveAsync(navigator.GoToChangePasswordAsync);
                    return;

                case PasskeyLoginStatus.Cancelled:
                    return;

                case PasskeyLoginStatus.Unavailable:
                    OffersPasskey = false;
                    if (OffersTotp || OffersBackupCode)
                    {
                        ErrorMessage = PasskeyErrorCopy.Unavailable;
                    }
                    else
                    {
                        MarkSpent(UnsupportedMethodMessage);
                    }

                    return;

                case PasskeyLoginStatus.ChallengeSpent:
                    MarkSpent(string.Equals(result.ErrorCode, RateLimitedDetail, StringComparison.Ordinal)
                        ? RateLimitedMessage
                        : ExpiredMessage);
                    return;

                default:
                    ErrorMessage = PasskeyErrorCopy.Describe(result);
                    return;
            }
        }
        catch (Exception)
        {
            ErrorMessage = UnreachableMessage;
        }
        finally
        {
            IsBusy = false;
            verificationInFlight = false;

            if (cancelPending)
            {
                cancelPending = false;
                await LeaveAsync(navigator.GoToLoginAsync);
            }
        }
    }

    [RelayCommand]
    private async Task SubmitAsync()
    {
        if (IsBusy || IsSpent)
        {
            return;
        }

        var token = challengeState.ChallengeToken;
        if (!challengeState.IsPending || string.IsNullOrWhiteSpace(token))
        {
            MarkSpent(MissingChallengeMessage);
            return;
        }

        if (!TryReadSubmission(out var totp, out var backupCodeValue))
        {
            return;
        }

        ErrorMessage = string.Empty;
        IsBusy = true;

        verificationInFlight = true;
        try
        {
            var response = await sessionService.VerifyTwoFactorAsync(token, totp, backupCodeValue);

            await HandleVerifiedAsync(response);
        }
        catch (ApiException exception)
        {
            ApplyRejection(exception);
        }
        catch (Exception)
        {
            ErrorMessage = UnreachableMessage;
        }
        finally
        {
            IsBusy = false;
            verificationInFlight = false;

            if (cancelPending)
            {
                cancelPending = false;
                await LeaveAsync(navigator.GoToLoginAsync);
            }
        }
    }

    private bool TryReadSubmission(out string? totp, out string? backupCodeValue)
    {
        totp = null;
        backupCodeValue = null;
        if (IsBackupCodeMode)
        {
            backupCodeValue = BackupCode.Trim();
            if (backupCodeValue.Length == 0)
            {
                ErrorMessage = BackupCodeRequiredMessage;
                return false;
            }
        }
        else
        {
            totp = TotpCode.Trim();
            if (totp.Length != TotpCodeLength)
            {
                ErrorMessage = TotpIncompleteMessage;
                return false;
            }
        }

        return true;
    }

    private async Task HandleVerifiedAsync(LoginClientResponse response)
    {
        if (response.RequiresPasswordChange || response.User?.MustChangePassword == true)
        {
            if (!challengeState.IsPending && response.User is null)
            {
                return;
            }

            MarkSpent(string.Empty);

            bootstrapPasswordFlowState.Begin(string.Empty);
            await LeaveAsync(navigator.GoToChangePasswordAsync);
            return;
        }

        if (response.User is null)
        {
            ErrorMessage = VerificationFailedMessage;
            return;
        }

        challengeState.Clear();
        TotpCode = string.Empty;
        BackupCode = string.Empty;
        await LeaveAsync(navigator.GoToHomeAsync);

        await WarnIfBackupCodesAreLowAsync(response.LowBackupCodes);
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        challengeState.Clear();

        challengeBinding.Clear();

        TotpCode = string.Empty;
        BackupCode = string.Empty;

        if (verificationInFlight)
        {
            cancelPending = true;
            return;
        }

        await LeaveAsync(navigator.GoToLoginAsync);
    }

    private async Task WarnIfBackupCodesAreLowAsync(bool lowBackupCodes)
    {
        if (lowBackupCodes)
        {
            await navigator.GoToBackupCodesLowAsync();
        }
    }

    private async Task LeaveAsync(Func<Task> destination)
    {
        if (hasLeft)
        {
            return;
        }

        hasLeft = true;
        await destination();
    }

    private void ChooseMethod(bool useBackupCode)
    {
        if (IsSpent)
        {
            return;
        }

        IsBackupCodeMode = useBackupCode;

        TotpCode = string.Empty;
        BackupCode = string.Empty;
        ErrorMessage = string.Empty;
        ShowsMethodChooser = false;
    }

    private void MarkSpent(string message)
    {
        challengeState.Clear();

        challengeBinding.Clear();

        TotpCode = string.Empty;
        BackupCode = string.Empty;
        ShowsMethodChooser = false;
        IsSpent = true;
        ErrorMessage = message;
    }

    private void ApplyRejection(ApiException exception)
    {
        switch (exception.Message)
        {
            case ChallengeExpiredDetail:
                MarkSpent(ExpiredMessage);
                return;

            case RateLimitedDetail:
                MarkSpent(RateLimitedMessage);
                return;

            case WrongCodeDetail:
                ErrorMessage = WrongCodeMessage;
                return;

            case UnknownBackupCodeDetail:
                ErrorMessage = UnknownBackupCodeMessage;
                return;
        }

        if (exception.StatusCode == TooManyRequestsStatusCode)
        {
            MarkSpent(RateLimitedMessage);
            return;
        }

        ErrorMessage = VerificationFailedMessage;
    }
}
