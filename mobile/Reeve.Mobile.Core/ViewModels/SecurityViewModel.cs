using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public enum SecurityScreenStep
{
    Status,

    ChooseMethod,

    SaveCodes,

    ConfirmCode,

    SavePasskeyCodes,
}

public sealed partial class SecurityViewModel : ObservableObject
{
    public const string Headline = "Two-factor sign-in";

    public const string CloseActionLabel = "Close";

    public const string EnableActionLabel = "Turn on two-factor sign-in";

    public const string AddAnotherWayActionLabel = "Add another way to sign in";

    public const string ChoosePasskeyActionLabel = "Use this phone";

    public const string ChooseTotpActionLabel = "Use an authenticator app";

    public const string CancelMethodChoiceActionLabel = "Not now";

    public const string PasskeysSectionHeading = "Passkeys";

    public const string ChooseMethodTitle = "How do you want to sign in?";

    public const string ChoosePasskeyHint = "Your fingerprint, face or screen lock";

    public const string ChooseTotpHint = "A 6-digit code that changes every 30 seconds";

    public const string PasskeyAlreadyRegisteredHint =
        "One passkey is already registered. A phone can only be registered once, so this will only work from a phone "
        + "that is not on the list yet.";

    public const string DisableActionLabel = "Turn two-factor sign-in off";

    public const string PasswordFieldLabel = "Your password";

    public const string StepUpAnnouncement =
        "After your password, you will be asked to confirm with a code from your authenticator app or a backup "
        + "code. Confirming with a backup code uses that code up.";

    public const string StepUpAnnouncementWithoutPassword =
        "You will be asked to confirm with a code from your authenticator app, a backup code, or the passkey on "
        + "this phone. Confirming with a backup code uses that code up.";

    public string StepUpNotice => RequiresPassword ? StepUpAnnouncement : StepUpAnnouncementWithoutPassword;

    public const string ConfirmDisableActionLabel = "Turn it off";

    public const string CancelDisableActionLabel = "Keep it on";

    public const string SaveCodesTitle = "Save your backup codes";

    public const string SaveCodesExplanation =
        "These are shown once and never again. Each one signs you in a single time if you lose your phone.";

    public const string CopyCodesActionLabel = "Copy codes";

    public const string AcknowledgeCodesLabel = "I have saved these codes somewhere safe";

    public const string ContinueActionLabel = "Continue";

    public const string CancelEnrollmentActionLabel = "Cancel";

    public const string PasskeyCodesTitle = "Passkey added — save your backup codes";

    public const string PasskeyCodesExplanation =
        "Your passkey is registered and ready. These backup codes are shown once and never again — each one signs "
        + "you in a single time if you ever lose access to your passkey.";

    public const string PasskeyCodesDoneActionLabel = "Done";

    public const string ExistingCodesKeptNotice =
        "Your account already has backup codes, so no new ones were issued and the set you saved earlier still "
        + "works. If you no longer have it, use Generate new codes on the previous screen.";

    public const string ConfirmStepTitle = "Add Reeve to your authenticator";

    public const string OpenAuthenticatorActionLabel = "Open in your authenticator app";

    public const string ManualKeyHint = "Or type this setup key in by hand";

    public const string CopySecretActionLabel = "Copy setup key";

    public const string ShowQrActionLabel = "Show a QR code for another device";

    public const string TotpFieldHint = "Then enter the 6-digit code it shows";

    public const string TotpPlaceholder = "000000";

    public const string ConfirmEnrollmentActionLabel = "Turn two-factor sign-in on";

    public const string RegenerateCodesActionLabel = "Generate new codes";

    public const string FewBackupCodesSummary =
        "Two-factor sign-in is on, but only a few backup codes are left. Generate a new set now, while "
        + "you still have one to confirm with.";

    public const string RegenerateCodesHint =
        "Replaces every backup code on the account. Do this if you have lost the list, or think someone else has "
        + "seen it.";

    public const string ConfirmRegenerateActionLabel = "Replace my codes";

    public const string CancelRegenerateActionLabel = "Keep the codes I have";

    public const string RegenerateWarning =
        "This replaces every backup code on the account. Any list or printout you kept stops working the moment "
        + "the new codes are issued.";

    public const string ReplacementCodesTitle = "Save your new backup codes";

    public const string ReplacementCodesExplanation =
        "These replace every backup code you had before — the old ones no longer work. They are shown once and "
        + "never again, and each one signs you in a single time.";

    public const string StatusOffSummary = "Off. Your password alone signs you in.";

    public const string StatusUnfinishedSummary = "Setup was started but never finished.";

    public const string StatusPasskeyOnlySummary = "On — this phone.";

    public const string StatusManyPasskeysSummaryFormat = "On — {0} passkeys.";

    public const string StatusTotpOnlySummary = "On — an authenticator app.";

    public const string StatusBothFactorsSummary = "On — this phone and an authenticator app.";

    public const string StatusOnSummaryFormat = "{0} backup codes left.";

    public const string StatusOneBackupCodeSummary = "1 backup code left.";

    public const string StatusNoBackupCodesSummary =
        "Every backup code has been used. Lose the phone with your authenticator on it and there is no way "
        + "back into this account. Turn two-factor sign-in off and set it up again to be issued a new set.";

    public const string StatusUnavailableMessage =
        "Your two-factor settings could not be read. Try again in a moment.";

    public const string StatusUnreachableMessage =
        "The server could not be reached. Check the connection and try again.";

    public const string StatusTimedOutMessage = "The request timed out. Try again.";

    public const string AlreadyOnMessage =
        "Two-factor sign-in is already on for this account. Turn it off first if you want to set it up again.";

    public const string EnrollRateLimitedMessage =
        "Too many setup attempts. Wait a while, then try again.";

    public const string EnrollFailedMessage =
        "Setup could not be started. Try again in a moment.";

    public const string BackupCodesUnacknowledgedMessage =
        "Confirm you have saved your backup codes before you continue.";

    public const string NoAuthenticatorAppMessage =
        "No app on this phone opened the setup link. Install an authenticator, then type the setup key below into it "
        + "by hand — or show the QR code and scan it with an authenticator on another device.";

    public const string ClipboardFailedMessage =
        "That did not copy. Nothing has been lost — take it off the screen by hand instead.";

    public const string DiscardWarningTitle = "Your backup codes have not been saved";

    public const string DiscardWarningMessage =
        "These ten codes are shown once. Leaving now discards them along with the setup, and you would have to "
        + "start again to get a new set. Tap Cancel once more if that is what you want.";

    public const string DiscardWarningDismiss = "Back to the codes";

    public const int TotpCodeLength = 6;

    public const string TotpCodeLengthMessage = "Enter the 6-digit code from your authenticator app.";

    public const string EnrollmentUnconfirmedDetail = "enrollment_unconfirmed";

    public const string WrongTotpMessage =
        "That code did not match. Codes change every 30 seconds — check the current one and try again.";

    public const string EnrollmentGoneMessage =
        "This setup is no longer on the account. Start setup again to be issued a new key and a new set of backup "
        + "codes.";

    public const string ConfirmFailedMessage =
        "That code could not be checked. Your setup is still waiting — try again in a moment.";

    public const string EnabledNotice = "Two-factor sign-in is on. You will be asked for a code next time you sign in.";

    public const string PasswordRequiredMessage = "Enter your password to turn two-factor sign-in off.";

    public const string WrongPasswordMessage = "That password is not correct.";

    public const string DisableRateLimitedMessage =
        "Too many password attempts. Wait a few minutes, then try again.";

    public const string DisableFailedMessage =
        "Two-factor sign-in could not be turned off. Try again in a moment.";

    public const string DisabledNotice = "Two-factor sign-in is off. Your password alone signs you in again.";

    public const string PasskeyAddedMessageFormat = "Passkey \"{0}\" added.";
    public const string PasskeyCodesNotShownMessage =
        "Its backup codes could not be shown. If you need backup codes, regenerate them.";

    public const string RegeneratePasswordRequiredMessage =
        "Enter your password to generate a new set of backup codes.";

    public const string RegenerateFailedMessage =
        "New codes could not be issued. The codes you have now still work — try again in a moment.";

    public const string RegenerateUnreadableResponseMessage =
        "The app could not read the server's reply, so your backup codes may already have been replaced. Check "
        + "the count on this screen — if a new set was issued, generate one more so you have codes you can save.";

    public const string StepUpExpiredMessage =
        "Your confirmation has expired. You will be asked to confirm again — and if you confirm with a backup "
        + "code, that uses up another one.";

    private const string StepUpRequiredDetail = "step_up_required";

    private readonly ITwoFactorApiClient twoFactorApi;
    private readonly ITwoFactorEnrollmentState enrollmentState;
    private readonly IDialogService dialogService;
    private readonly IAuthenticatorAppLauncher authenticatorAppLauncher;
    private readonly IAppNavigator navigator;

    private readonly PasskeyEnrollmentCoordinator passkeyEnrollment;

    private readonly IDeviceNameProvider deviceNameProvider;

    private readonly IPasskeyRecoveryCodeState passkeyCodeState;

    private readonly IStepUpPrompt stepUpPrompt;

    private readonly IAuthApiClient authApiClient;

    private readonly ISessionService sessionService;

    private bool discardWarned;

    private bool commitInFlight;

    private (StepUpPurpose Purpose, string Token)? heldStepUp;

    public SecurityViewModel(
        ITwoFactorApiClient twoFactorApi,
        ITwoFactorEnrollmentState enrollmentState,
        IDialogService dialogService,
        IAuthenticatorAppLauncher authenticatorAppLauncher,
        IAppNavigator navigator,
        PasskeyEnrollmentCoordinator passkeyEnrollment,
        IDeviceNameProvider deviceNameProvider,
        IPasskeyRecoveryCodeState passkeyCodeState,
        IStepUpPrompt stepUpPrompt,
        IAuthApiClient authApiClient,
        ISessionService sessionService)
    {
        this.stepUpPrompt = stepUpPrompt;
        this.authApiClient = authApiClient;
        this.sessionService = sessionService;
        this.twoFactorApi = twoFactorApi;
        this.enrollmentState = enrollmentState;
        this.dialogService = dialogService;
        this.authenticatorAppLauncher = authenticatorAppLauncher;
        this.navigator = navigator;
        this.passkeyEnrollment = passkeyEnrollment;
        this.deviceNameProvider = deviceNameProvider;
        this.passkeyCodeState = passkeyCodeState;
    }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsStatusStep))]
    [NotifyPropertyChangedFor(nameof(ShowsChooseMethodStep))]
    [NotifyPropertyChangedFor(nameof(ShowsBackupCodesStep))]
    [NotifyPropertyChangedFor(nameof(ShowsConfirmStep))]
    [NotifyPropertyChangedFor(nameof(ShowsPasskeyCodesStep))]
    [NotifyPropertyChangedFor(nameof(ShowsExistingCodesNotice))]
    public partial SecurityScreenStep Step { get; set; } = SecurityScreenStep.Status;

    [ObservableProperty]
    public partial bool Enrolled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsEnrollAction))]
    [NotifyPropertyChangedFor(nameof(ShowsDisableAction))]
    [NotifyPropertyChangedFor(nameof(HasNoBackupCodesLeft))]
    [NotifyPropertyChangedFor(nameof(HasFewBackupCodesLeft))]
    [NotifyPropertyChangedFor(nameof(ShowsRegenerateAction))]
    public partial bool Confirmed { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsEnrollAction))]
    [NotifyPropertyChangedFor(nameof(ShowsAddAnotherWayAction))]
    [NotifyPropertyChangedFor(nameof(ShowsDisableAction))]
    [NotifyPropertyChangedFor(nameof(HasNoBackupCodesLeft))]
    [NotifyPropertyChangedFor(nameof(HasFewBackupCodesLeft))]
    [NotifyPropertyChangedFor(nameof(ShowsRegenerateAction))]
    [NotifyPropertyChangedFor(nameof(RegenerateRowCaption))]
    public partial bool TwoFactorEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPasskeys))]
    public partial int ActivePasskeys { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepUpNotice))]
    public partial bool RequiresPassword { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoBackupCodesLeft))]
    [NotifyPropertyChangedFor(nameof(HasFewBackupCodesLeft))]
    [NotifyPropertyChangedFor(nameof(ShowsRegenerateAction))]
    [NotifyPropertyChangedFor(nameof(RegenerateRowCaption))]
    public partial int RemainingBackupCodes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsEnrollAction))]
    [NotifyPropertyChangedFor(nameof(ShowsAddAnotherWayAction))]
    [NotifyPropertyChangedFor(nameof(ShowsDisableAction))]
    [NotifyPropertyChangedFor(nameof(ShowsRegenerateAction))]
    public partial bool StatusKnown { get; set; }

    [ObservableProperty]
    public partial string StatusSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanAddPasskey { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackupCodesText))]
    [NotifyPropertyChangedFor(nameof(EnrollmentIssuedCodes))]
    [NotifyPropertyChangedFor(nameof(ShowsExistingCodesNotice))]
    public partial IReadOnlyList<string> BackupCodes { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasskeyBackupCodesText))]
    public partial IReadOnlyList<string> PasskeyBackupCodes { get; set; } = [];

    [ObservableProperty]
    public partial bool PasskeyCodesAcknowledged { get; set; }

    [ObservableProperty]
    public partial string Secret { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QrPayload))]
    public partial string OtpAuthUri { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QrPayload))]
    public partial bool ShowsQrCode { get; set; }

    [ObservableProperty]
    public partial bool BackupCodesAcknowledged { get; set; }

    [ObservableProperty]
    public partial string TotpCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowsDisableForm { get; set; }

    [ObservableProperty]
    public partial string CurrentPassword { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowsRegenerateForm { get; set; }

    [ObservableProperty]
    public partial string RecoveryCodesTitle { get; set; } = PasskeyCodesTitle;

    [ObservableProperty]
    public partial string RecoveryCodesExplanation { get; set; } = PasskeyCodesExplanation;

    public string BackupCodesText => string.Join(Environment.NewLine, BackupCodes);

    public string PasskeyBackupCodesText => string.Join(Environment.NewLine, PasskeyBackupCodes);

    public string QrPayload => ShowsQrCode ? OtpAuthUri : string.Empty;

    public bool ShowsStatusStep => Step == SecurityScreenStep.Status;

    public bool ShowsChooseMethodStep => Step == SecurityScreenStep.ChooseMethod;

    public bool ShowsBackupCodesStep => Step == SecurityScreenStep.SaveCodes;

    public bool ShowsConfirmStep => Step == SecurityScreenStep.ConfirmCode;

    public bool ShowsPasskeyCodesStep => Step == SecurityScreenStep.SavePasskeyCodes;

    public bool EnrollmentIssuedCodes => BackupCodes.Count > 0;

    public bool ShowsExistingCodesNotice => ShowsConfirmStep && !EnrollmentIssuedCodes;

    public bool ShowsEnrollAction => StatusKnown && !TwoFactorEnabled;

    public bool ShowsAddAnotherWayAction => StatusKnown && TwoFactorEnabled;

    public bool ShowsDisableAction => StatusKnown && TwoFactorEnabled;

    public bool HasNoBackupCodesLeft => TwoFactorEnabled && RemainingBackupCodes <= 0;

    public bool HasFewBackupCodesLeft =>
        TwoFactorEnabled && RemainingBackupCodes is > 0 and <= AuthConstants.LowBackupCodeThreshold;

    public bool ShowsRegenerateAction => StatusKnown && TwoFactorEnabled;

    public string RegenerateRowCaption =>
        HasFewBackupCodesLeft || HasNoBackupCodesLeft ? FewBackupCodesSummary : RegenerateCodesHint;

    public bool HasPasskeys => ActivePasskeys > 0;

    public ObservableCollection<PasskeyListItem> Passkeys { get; } = [];

    [RelayCommand]
    public async Task InitializeAsync()
    {
        if (enrollmentState.IsPending)
        {
            AdoptParkedEnrollment();
            Step = EnrollmentIssuedCodes ? SecurityScreenStep.SaveCodes : SecurityScreenStep.ConfirmCode;
        }

        if (passkeyCodeState.IsPending)
        {
            PasskeyBackupCodes = passkeyCodeState.BackupCodes;
            PasskeyCodesAcknowledged = passkeyCodeState.Acknowledged;

            ApplyRecoveryCodeCaption(passkeyCodeState.ReplacesPreviousCodes);
            Step = SecurityScreenStep.SavePasskeyCodes;
        }

        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            ApplyStatus(await twoFactorApi.GetStatusAsync());
            ErrorMessage = string.Empty;
        }
        catch (ApiException)
        {
            ErrorMessage = StatusUnavailableMessage;
        }
        catch (OperationCanceledException)
        {
            ErrorMessage = StatusTimedOutMessage;
        }
        catch (HttpRequestException)
        {
            ErrorMessage = StatusUnreachableMessage;
        }
        catch (Exception)
        {
            ErrorMessage = StatusUnavailableMessage;
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshPasskeysAsync();
    }

    private async Task RefreshPasskeysAsync()
    {
        IReadOnlyList<WebAuthnCredentialResponse> credentials;
        try
        {
            credentials = await authApiClient.GetWebAuthnCredentialsAsync(sessionService.BaseUrl);
        }
        catch (Exception)
        {
            return;
        }

        Passkeys.Clear();
        foreach (var credential in credentials.OrderByDescending(credential => credential.CreatedAt))
        {
            Passkeys.Add(PasskeyListItem.From(credential));
        }
    }

    [RelayCommand]
    private void OpenMethodChooser()
    {
        if (commitInFlight)
        {
            return;
        }

        if (!ShowsEnrollAction && !ShowsAddAnotherWayAction)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        CurrentPassword = string.Empty;
        ShowsDisableForm = false;
        ShowsRegenerateForm = false;
        Step = SecurityScreenStep.ChooseMethod;
    }

    [RelayCommand]
    private async Task ChooseAuthenticatorAppAsync()
    {
        if (IsBusy)
        {
            return;
        }

        Step = SecurityScreenStep.Status;
        await BeginEnrollmentAsync();
    }

    [RelayCommand]
    private async Task ChoosePasskeyAsync()
    {
        if (IsBusy)
        {
            return;
        }

        Step = SecurityScreenStep.Status;
        await AddPasskeyAsync();
    }

    [RelayCommand]
    private void CancelMethodChoice()
    {
        if (Step != SecurityScreenStep.ChooseMethod)
        {
            return;
        }

        ErrorMessage = string.Empty;
        Step = SecurityScreenStep.Status;
    }

    [RelayCommand]
    private async Task BeginEnrollmentAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        IsBusy = true;
        try
        {
            var stepUpToken = await ProveStepUpAsync(StepUpPurpose.AddFactor);
            if (string.IsNullOrEmpty(stepUpToken))
            {
                return;
            }

            var enrollment = await twoFactorApi.BeginEnrollmentAsync(
                new TotpEnrollRequest { StepUpToken = stepUpToken });

            enrollmentState.Begin(enrollment.Secret, enrollment.QrCodeUrl, enrollment.BackupCodes);
            AdoptParkedEnrollment();
            discardWarned = false;

            Step = EnrollmentIssuedCodes ? SecurityScreenStep.SaveCodes : SecurityScreenStep.ConfirmCode;
        }
        catch (ApiException exception)
        {
            ErrorMessage = exception.StatusCode switch
            {
                409 => AlreadyOnMessage,
                429 => EnrollRateLimitedMessage,
                _ => DescribeGatedFailure(exception, EnrollFailedMessage),
            };
        }
        catch (OperationCanceledException)
        {
            ErrorMessage = StatusTimedOutMessage;
        }
        catch (HttpRequestException)
        {
            ErrorMessage = StatusUnreachableMessage;
        }
        catch (Exception)
        {
            ErrorMessage = EnrollFailedMessage;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddPasskeyAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        IsBusy = true;
        try
        {
            var friendlyName = DeviceNameFallback.Apply(deviceNameProvider.DeviceName);

            var stepUpToken = await ProveStepUpAsync(StepUpPurpose.AddFactor);
            if (string.IsNullOrEmpty(stepUpToken))
            {
                return;
            }

            var result = await passkeyEnrollment.EnrollAsync(friendlyName, stepUpToken);
            switch (result.Status)
            {
                case PasskeyEnrollmentStatus.Enrolled:
                    StatusMessage = string.Format(
                        CultureInfo.CurrentCulture,
                        PasskeyAddedMessageFormat,
                        result.Credential?.FriendlyName ?? friendlyName);
                    if (result.CodesNotShown)
                    {
                        StatusMessage += " " + PasskeyCodesNotShownMessage;
                    }

                    if (result.BackupCodes.Count > 0)
                    {
                        passkeyCodeState.Present(result.BackupCodes);
                        PasskeyBackupCodes = result.BackupCodes;
                        PasskeyCodesAcknowledged = false;

                        ApplyRecoveryCodeCaption(replacesPreviousCodes: false);
                        Step = SecurityScreenStep.SavePasskeyCodes;
                    }

                    await RefreshPasskeysAsync();
                    await ReadStatusAfterTheFactorChangedAsync();
                    return;

                case PasskeyEnrollmentStatus.Cancelled:
                    return;

                case PasskeyEnrollmentStatus.AlreadyRegistered:
                    StatusMessage = result.Message ?? PasskeyEnrollmentCopy.AlreadyRegistered;
                    return;

                case PasskeyEnrollmentStatus.Unavailable:
                case PasskeyEnrollmentStatus.NotConfigured:
                    CanAddPasskey = false;
                    ErrorMessage = result.Message ?? PasskeyEnrollmentCopy.Failed;
                    return;

                default:
                    ErrorMessage = result.Message ?? PasskeyEnrollmentCopy.Failed;
                    return;
            }
        }
        catch (OperationCanceledException)
        {
            ErrorMessage = StatusTimedOutMessage;
        }
        catch (HttpRequestException)
        {
            ErrorMessage = StatusUnreachableMessage;
        }
        catch (Exception)
        {
            ErrorMessage = PasskeyEnrollmentCopy.Failed;
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnPasskeyCodesAcknowledgedChanged(bool value)
    {
        if (value)
        {
            passkeyCodeState.Acknowledge();
        }
    }

    [RelayCommand]
    private void DismissPasskeyCodes()
    {
        if (Step != SecurityScreenStep.SavePasskeyCodes)
        {
            return;
        }

        if (!PasskeyCodesAcknowledged)
        {
            ErrorMessage = BackupCodesUnacknowledgedMessage;
            return;
        }

        passkeyCodeState.Clear();
        PasskeyBackupCodes = [];
        PasskeyCodesAcknowledged = false;

        ApplyRecoveryCodeCaption(replacesPreviousCodes: false);
        ErrorMessage = string.Empty;
        Step = SecurityScreenStep.Status;
    }

    private void ApplyRecoveryCodeCaption(bool replacesPreviousCodes)
    {
        RecoveryCodesTitle = replacesPreviousCodes ? ReplacementCodesTitle : PasskeyCodesTitle;
        RecoveryCodesExplanation =
            replacesPreviousCodes ? ReplacementCodesExplanation : PasskeyCodesExplanation;
    }

    public void NoteClipboardFailure() => ErrorMessage = ClipboardFailedMessage;

    partial void OnBackupCodesAcknowledgedChanged(bool value)
    {
        if (value)
        {
            enrollmentState.AcknowledgeBackupCodes();
        }
    }

    [RelayCommand]
    private void ContinueToConfirm()
    {
        if (Step != SecurityScreenStep.SaveCodes)
        {
            return;
        }

        if (!BackupCodesAcknowledged)
        {
            ErrorMessage = BackupCodesUnacknowledgedMessage;
            return;
        }

        ErrorMessage = string.Empty;
        Step = SecurityScreenStep.ConfirmCode;
    }

    [RelayCommand]
    private async Task OpenAuthenticatorAppAsync()
    {
        if (string.IsNullOrWhiteSpace(OtpAuthUri))
        {
            return;
        }

        bool opened;
        try
        {
            opened = await authenticatorAppLauncher.TryOpenAsync(OtpAuthUri);
        }
        catch (Exception)
        {
            opened = false;
        }

        ErrorMessage = opened ? string.Empty : NoAuthenticatorAppMessage;
    }

    [RelayCommand]
    private void ToggleQrCode() => ShowsQrCode = !ShowsQrCode && !string.IsNullOrWhiteSpace(OtpAuthUri);

    private bool TryReadEnrollmentCode(out string code)
    {
        code = string.Empty;
        if (IsBusy)
        {
            return false;
        }

        if (EnrollmentIssuedCodes && !BackupCodesAcknowledged)
        {
            ErrorMessage = BackupCodesUnacknowledgedMessage;
            return false;
        }

        if (Step != SecurityScreenStep.ConfirmCode)
        {
            return false;
        }

        code = TotpCode.Trim();
        if (code.Length != TotpCodeLength)
        {
            ErrorMessage = TotpCodeLengthMessage;
            return false;
        }

        return true;
    }

    private static string ConfirmEnrollmentRejection(ApiException exception) =>
        exception.StatusCode switch
        {
            400 when exception.Message.Contains(
                EnrollmentUnconfirmedDetail, StringComparison.OrdinalIgnoreCase) => WrongTotpMessage,
            400 => EnrollmentGoneMessage,
            429 => EnrollRateLimitedMessage,
            _ => ConfirmFailedMessage,
        };

    [RelayCommand]
    private async Task ConfirmEnrollmentAsync()
    {
        if (!TryReadEnrollmentCode(out var code))
        {
            return;
        }

        ErrorMessage = string.Empty;
        IsBusy = true;
        commitInFlight = true;
        try
        {
            var stepUpToken = await ProveStepUpAsync(StepUpPurpose.AddFactor);
            if (string.IsNullOrEmpty(stepUpToken))
            {
                return;
            }

            await twoFactorApi.ConfirmEnrollmentAsync(
                new TotpVerifyEnrollmentRequest(code) { StepUpToken = stepUpToken });

            heldStepUp = null;

            DiscardEnrollment();
            StatusMessage = EnabledNotice;
            await ReadStatusAfterTheFactorChangedAsync();
        }
        catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
        {
            if (exception is WriteUnconfirmedException)
            {
                TotpCode = string.Empty;
                heldStepUp = null;
                DiscardEnrollment();
            }

            await WriteOutcomeHandler.TryHandleAsync(exception, message => StatusMessage = message, ReadStatusAfterTheFactorChangedAsync);
        }
        catch (ApiException exception) when (exception.StatusCode == 409)
        {
            DiscardEnrollment();
            await ReadStatusAfterTheFactorChangedAsync();
            ErrorMessage = AlreadyOnMessage;
        }
        catch (ApiException exception)
        {
            TotpCode = string.Empty;

            ErrorMessage = ConfirmEnrollmentRejection(exception);
        }
        catch (OperationCanceledException)
        {
            TotpCode = string.Empty;
            ErrorMessage = StatusTimedOutMessage;
        }
        catch (HttpRequestException)
        {
            TotpCode = string.Empty;
            ErrorMessage = StatusUnreachableMessage;
        }
        catch (Exception)
        {
            TotpCode = string.Empty;
            ErrorMessage = ConfirmFailedMessage;
        }
        finally
        {
            commitInFlight = false;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void BeginDisable()
    {
        if (!ShowsDisableAction)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        CurrentPassword = string.Empty;

        ShowsRegenerateForm = false;
        ShowsDisableForm = true;
    }

    [RelayCommand]
    private void CancelDisable()
    {
        if (commitInFlight)
        {
            return;
        }

        CurrentPassword = string.Empty;
        ErrorMessage = string.Empty;
        ShowsDisableForm = false;
    }

    [RelayCommand]
    private async Task ConfirmDisableAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (!ShowsDisableForm)
        {
            return;
        }

        if (RequiresPassword && string.IsNullOrWhiteSpace(CurrentPassword))
        {
            CurrentPassword = string.Empty;
            ErrorMessage = PasswordRequiredMessage;
            return;
        }

        var stepUpToken = await ProveStepUpAsync(StepUpPurpose.DisableTwoFactor);
        if (string.IsNullOrEmpty(stepUpToken))
        {
            return;
        }

        ErrorMessage = string.Empty;
        IsBusy = true;
        commitInFlight = true;
        try
        {
            await twoFactorApi.DisableAsync(
                new TotpDisableRequest(RequiresPassword ? CurrentPassword : null) { StepUpToken = stepUpToken });

            CurrentPassword = string.Empty;
            ShowsDisableForm = false;
            heldStepUp = null;
            DiscardEnrollment();
            StatusMessage = DisabledNotice;
            await ReadStatusAfterTheFactorChangedAsync();
        }
        catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
        {
            if (exception is WriteUnconfirmedException)
            {
                CurrentPassword = string.Empty;
                ShowsDisableForm = false;
                heldStepUp = null;
                DiscardEnrollment();
            }

            await WriteOutcomeHandler.TryHandleAsync(exception, message => StatusMessage = message, ReadStatusAfterTheFactorChangedAsync);
        }
        catch (ApiException exception)
        {
            CurrentPassword = string.Empty;
            ErrorMessage = DescribeGatedFailure(exception, DisableFailedMessage);
        }
        catch (OperationCanceledException)
        {
            CurrentPassword = string.Empty;
            ErrorMessage = StatusTimedOutMessage;
        }
        catch (HttpRequestException)
        {
            CurrentPassword = string.Empty;
            ErrorMessage = StatusUnreachableMessage;
        }
        catch (Exception)
        {
            CurrentPassword = string.Empty;
            ErrorMessage = DisableFailedMessage;
        }
        finally
        {
            commitInFlight = false;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void BeginRegenerate()
    {
        if (!ShowsRegenerateAction)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        CurrentPassword = string.Empty;
        ShowsDisableForm = false;
        ShowsRegenerateForm = true;
    }

    [RelayCommand]
    private void CancelRegenerate()
    {
        if (commitInFlight)
        {
            return;
        }

        CurrentPassword = string.Empty;
        ErrorMessage = string.Empty;
        ShowsRegenerateForm = false;
    }

    [RelayCommand]
    private async Task RegenerateBackupCodesAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (!ShowsRegenerateForm)
        {
            return;
        }

        if (RequiresPassword && string.IsNullOrWhiteSpace(CurrentPassword))
        {
            CurrentPassword = string.Empty;
            ErrorMessage = RegeneratePasswordRequiredMessage;
            return;
        }

        var stepUpToken = await ProveStepUpAsync(StepUpPurpose.RegenerateBackupCodes);
        if (string.IsNullOrEmpty(stepUpToken))
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        IsBusy = true;
        commitInFlight = true;
        try
        {
            var regenerated = await twoFactorApi.RegenerateBackupCodesAsync(
                new BackupCodeRegenerateRequest(RequiresPassword ? CurrentPassword : null)
                {
                    StepUpToken = stepUpToken,
                });

            CurrentPassword = string.Empty;
            ShowsRegenerateForm = false;
            heldStepUp = null;

            passkeyCodeState.Present(regenerated.BackupCodes, replacesPreviousCodes: true);
            PasskeyBackupCodes = regenerated.BackupCodes;
            PasskeyCodesAcknowledged = false;
            ApplyRecoveryCodeCaption(replacesPreviousCodes: true);
            Step = SecurityScreenStep.SavePasskeyCodes;

            await ReadStatusAfterTheFactorChangedAsync();
        }
        catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
        {
            if (exception is WriteUnconfirmedException)
            {
                CurrentPassword = string.Empty;
                ShowsRegenerateForm = false;
                heldStepUp = null;
                passkeyCodeState.Clear();
                PasskeyBackupCodes = [];
                PasskeyCodesAcknowledged = false;
                Step = SecurityScreenStep.Status;
            }

            await WriteOutcomeHandler.TryHandleAsync(exception,
                "The codes were not regenerated.",
                "New backup codes were generated but not shown. Regenerate them again to see the codes.",
                message => StatusMessage = message,
                ReadStatusAfterTheFactorChangedAsync);
        }
        catch (ApiException exception)
        {
            CurrentPassword = string.Empty;
            ErrorMessage = DescribeGatedFailure(exception, RegenerateFailedMessage);
        }
        catch (OperationCanceledException)
        {
            CurrentPassword = string.Empty;
            ErrorMessage = StatusTimedOutMessage;
        }
        catch (HttpRequestException)
        {
            CurrentPassword = string.Empty;
            ErrorMessage = StatusUnreachableMessage;
        }
        catch (Exception)
        {
            CurrentPassword = string.Empty;
            ErrorMessage = RegenerateUnreadableResponseMessage;
        }
        finally
        {
            commitInFlight = false;
            IsBusy = false;
        }
    }

    private async Task<string?> ProveStepUpAsync(StepUpPurpose purpose)
    {
        if (heldStepUp is { } held && held.Purpose == purpose)
        {
            return held.Token;
        }

        var token = await stepUpPrompt.ConfirmAsync(purpose);
        if (!string.IsNullOrEmpty(token))
        {
            heldStepUp = (purpose, token);
        }

        return token;
    }

    private string DescribeGatedFailure(ApiException exception, string fallback)
    {
        if (string.Equals(exception.Message, StepUpRequiredDetail, StringComparison.Ordinal))
        {
            heldStepUp = null;
            return StepUpExpiredMessage;
        }

        return exception.StatusCode switch
        {
            401 => WrongPasswordMessage,
            429 => DisableRateLimitedMessage,
            _ => fallback,
        };
    }

    private async Task ReadStatusAfterTheFactorChangedAsync()
    {
        try
        {
            ApplyStatus(await twoFactorApi.GetStatusAsync());
        }
        catch (Exception)
        {
            ErrorMessage = StatusUnavailableMessage;
        }
    }

    [RelayCommand]
    private async Task CancelEnrollmentAsync()
    {
        if (commitInFlight)
        {
            return;
        }

        if (Step == SecurityScreenStep.SaveCodes && !BackupCodesAcknowledged && !discardWarned)
        {
            discardWarned = true;
            await dialogService.DisplayAlertAsync(
                DiscardWarningTitle, DiscardWarningMessage, DiscardWarningDismiss);
            return;
        }

        DiscardEnrollment();
    }

    private void DiscardEnrollment()
    {
        enrollmentState.Clear();
        BackupCodes = [];
        Secret = string.Empty;
        ShowsQrCode = false;
        OtpAuthUri = string.Empty;
        BackupCodesAcknowledged = false;
        TotpCode = string.Empty;
        discardWarned = false;
        ErrorMessage = string.Empty;
        Step = SecurityScreenStep.Status;
    }

    [RelayCommand]
    private Task CloseAsync()
    {
        CurrentPassword = string.Empty;
        ShowsDisableForm = false;

        ShowsRegenerateForm = false;
        return navigator.GoBackAsync();
    }

    private void AdoptParkedEnrollment()
    {
        ShowsQrCode = false;
        Secret = enrollmentState.Secret ?? string.Empty;
        OtpAuthUri = enrollmentState.OtpAuthUri ?? string.Empty;
        BackupCodes = enrollmentState.BackupCodes;
        BackupCodesAcknowledged = enrollmentState.BackupCodesAcknowledged;
    }

    private void ApplyStatus(TotpStatusClientResponse status)
    {
        Enrolled = status.Enrolled;
        Confirmed = status.Confirmed;

        TwoFactorEnabled = status.TwoFactorEnabled;
        ActivePasskeys = status.ActivePasskeys;
        RequiresPassword = status.HasPassword;
        RemainingBackupCodes = status.RemainingBackupCodes;
        StatusSummary = SummaryFor(status);
        StatusKnown = true;

        if (status.Confirmed && enrollmentState.IsPending)
        {
            var recoveryCodesOnScreen = Step == SecurityScreenStep.SavePasskeyCodes;
            DiscardEnrollment();
            if (recoveryCodesOnScreen)
            {
                Step = SecurityScreenStep.SavePasskeyCodes;
            }
        }
    }

    private static string SummaryFor(TotpStatusClientResponse status)
    {
        if (!status.TwoFactorEnabled)
        {
            return status.Enrolled ? StatusUnfinishedSummary : StatusOffSummary;
        }

        var factors = (status.ActivePasskeys, status.Confirmed) switch
        {
            (<= 0, _) => StatusTotpOnlySummary,
            (_, true) => StatusBothFactorsSummary,
            (1, false) => StatusPasskeyOnlySummary,
            _ => string.Format(CultureInfo.CurrentCulture, StatusManyPasskeysSummaryFormat, status.ActivePasskeys),
        };

        var codes = status.RemainingBackupCodes switch
        {
            <= 0 => StatusNoBackupCodesSummary,
            1 => StatusOneBackupCodeSummary,
            var count => string.Format(CultureInfo.CurrentCulture, StatusOnSummaryFormat, count),
        };

        return factors + Environment.NewLine + codes;
    }
}
