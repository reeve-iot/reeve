using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class StepUpPrompt(IDialogService dialogService, StepUpCoordinator coordinator) : IStepUpPrompt
{
    public const string Title = "Confirm it is you";

    public const string Message =
        "Enter the 6-digit code from your authenticator app, or one of your backup codes.";

    public const string Accept = "Confirm";

    public const string Cancel = "Cancel";

    public const string Placeholder = "000000 or a backup code";

    public const string BackupCodeOnlyMessage = "Enter one of your backup codes.";

    public const string BackupCodeOnlyPlaceholder = "A backup code";

    public const string TotpOnlyMessage = "Enter the 6-digit code from your authenticator app.";

    public const string TotpOnlyPlaceholder = "000000";

    public const string PasskeyOrCodeMessage =
        "Confirm with the passkey on this phone, or enter a code instead.";

    public const string UsePasskeyAction = "Use your passkey";

    public const string EnterCodeAction = "Enter a code";

    public const string PasswordMessage =
        "This account has no second factor set up, so enter its password to confirm.";

    public const string PasswordPlaceholder = "Account password";

    public const int MaxPasswordLength = 256;

    public const int MaxAnswerLength = 64;

    public const int TotpCodeLength = 6;

    public async Task<string?> ConfirmAsync(StepUpPurpose purpose, CancellationToken cancellationToken = default)
    {
        var offer = await coordinator.ReadOfferAsync(purpose, cancellationToken);
        if (offer.ErrorCode is { } offerProblem)
        {
            await ReportAsync(StepUpCopy.For(StepUpStatus.Refused, offerProblem));
            return null;
        }

        var passkey = await TryPasskeyAsync(offer, purpose, cancellationToken);
        if (passkey.Done)
        {
            return passkey.Token;
        }

        if (!offer.OffersAnyCode)
        {
            if (offer.OffersPassword)
            {
                return await FinishAsync(await ConfirmWithPasswordAsync(purpose, cancellationToken));
            }

            await ReportAsync(StepUpCopy.For(StepUpStatus.Refused, StepUpCoordinator.NoMethodsCode));
            return null;
        }

        var typed = await PromptForCodeAsync(offer);
        if (string.IsNullOrEmpty(typed))
        {
            return null;
        }

        var result = await ConfirmWithCodeAsync(offer, purpose, typed, cancellationToken);

        if (result.ErrorCode == StepUpCoordinator.PasswordRequiredCode)
        {
            result = await ConfirmWithPasswordAsync(purpose, cancellationToken);
        }

        return await FinishAsync(result);
    }

    private async Task<(bool Done, string? Token)> TryPasskeyAsync(StepUpOffer offer, StepUpPurpose purpose, CancellationToken cancellationToken)
    {
        if (offer.OffersPasskey && coordinator.CanAnswerWithPasskey)
        {
            var usePasskey = !offer.OffersAnyCode || await AskWhetherToUsePasskeyAsync();
            if (usePasskey)
            {
                var result = await coordinator.ConfirmWithPasskeyAsync(purpose, cancellationToken);

                if (result.Status != StepUpStatus.Cancelled || !offer.OffersAnyCode)
                {
                    return (true, await FinishAsync(result));
                }
            }
        }
        else if (offer.OffersPasskey && !offer.OffersAnyCode && !offer.OffersPassword)
        {
            await ReportAsync(StepUpCopy.PasskeyUnavailable);
            return (true, null);
        }

        return (false, null);
    }

    private async Task<string?> PromptForCodeAsync(StepUpOffer offer)
    {
        var (message, placeholder) = offer switch
        {
            { OffersTotp: true, OffersBackupCode: true } => (Message, Placeholder),
            { OffersTotp: true } => (TotpOnlyMessage, TotpOnlyPlaceholder),
            _ => (BackupCodeOnlyMessage, BackupCodeOnlyPlaceholder),
        };

        string? answer;
        try
        {
            answer = await dialogService.DisplayPromptAsync(
                Title, message, Accept, Cancel, placeholder, MaxAnswerLength);
        }
        catch (Exception)
        {
            return null;
        }

        return answer?.Trim();
    }

    private async Task<StepUpResult> ConfirmWithCodeAsync(StepUpOffer offer, StepUpPurpose purpose, string typed, CancellationToken cancellationToken) =>
        offer switch
        {
            { OffersTotp: false } => await coordinator.ConfirmWithBackupCodeAsync(purpose, typed, cancellationToken),
            { OffersBackupCode: false } => await coordinator.ConfirmWithTotpAsync(purpose, typed, cancellationToken),
            _ when typed.Length == TotpCodeLength && typed.All(char.IsAsciiDigit) =>
                await coordinator.ConfirmWithTotpAsync(purpose, typed, cancellationToken),
            _ => await coordinator.ConfirmWithBackupCodeAsync(purpose, typed, cancellationToken),
        };

    private async Task<bool> AskWhetherToUsePasskeyAsync()
    {
        try
        {
            return await dialogService.DisplayConfirmAsync(
                Title, PasskeyOrCodeMessage, UsePasskeyAction, EnterCodeAction);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<string?> FinishAsync(StepUpResult result)
    {
        if (result.Status == StepUpStatus.Confirmed)
        {
            return result.Token;
        }

        await ReportAsync(result.Message);

        return null;
    }

    private async Task ReportAsync(string? message)
    {
        if (message is not { Length: > 0 })
        {
            return;
        }

        try
        {
            await dialogService.DisplayAlertAsync(Title, message, "OK");
        }
        catch (Exception)
        {
        }
    }

    private async Task<StepUpResult> ConfirmWithPasswordAsync(
        StepUpPurpose purpose, CancellationToken cancellationToken)
    {
        string? password;
        try
        {
            password = await dialogService.DisplayPromptAsync(
                Title, PasswordMessage, Accept, Cancel, PasswordPlaceholder, MaxPasswordLength);
        }
        catch (Exception)
        {
            return new StepUpResult(StepUpStatus.Cancelled, null, null);
        }

        if (string.IsNullOrEmpty(password))
        {
            return new StepUpResult(StepUpStatus.Cancelled, null, null);
        }

        return await coordinator.ConfirmWithPasswordAsync(purpose, password, cancellationToken);
    }
}
