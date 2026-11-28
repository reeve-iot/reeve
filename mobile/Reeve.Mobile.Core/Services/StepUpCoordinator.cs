using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public enum StepUpPurpose
{
    DisableTwoFactor,

    RevokeCredential,

    RegenerateBackupCodes,

    AddFactor,

    CreatePassword,
}

public enum StepUpStatus
{
    Confirmed,

    Cancelled,

    Refused,
}

public sealed record StepUpResult(StepUpStatus Status, string? Token, string? ErrorCode)
{
    public string? Message => StepUpCopy.For(Status, ErrorCode);
}

public static class StepUpCopy
{
    public const string Refused =
        "That could not be confirmed. Check the code and try again.";

    public const string Unreachable =
        "The server did not answer. Check your connection and try again in a moment.";

    public const string PasskeyUnavailable =
        "This phone cannot answer with a passkey — no passkey provider is set up on it. Use a code from your "
        + "authenticator app or a backup code instead.";

    public const string NoMethods =
        "This account cannot confirm it's you on this server right now. Nothing you can do here will change "
        + "that — ask whoever operates this Reeve server to look at it.";

    public const string ProviderOnly =
        "This account is confirmed by signing in with your identity provider, which the app cannot do yet. "
        + "Open Reeve in a web browser to finish this.";

    public const string PasswordRequired =
        "This account is confirmed with its password. Enter the account password to continue.";

    public const string PasswordNotOffered =
        "This account has a second factor, so a password will not confirm it. Use a code from your "
        + "authenticator app or a backup code.";

    public const string UserVerificationRequired =
        "Your device didn't check it was you. Unlock it with your fingerprint, face or screen lock, "
        + "then try again.";

    public static string? For(StepUpStatus status, string? errorCode) => status switch
    {
        StepUpStatus.Confirmed => null,
        StepUpStatus.Cancelled => null,
        _ => errorCode switch
        {
            StepUpCoordinator.UnreachableCode => Unreachable,
            StepUpCoordinator.PasskeyUnavailableCode => PasskeyUnavailable,
            StepUpCoordinator.NoMethodsCode => NoMethods,
            StepUpCoordinator.ProviderOnlyCode => ProviderOnly,
            StepUpCoordinator.PasswordNotOfferedCode => PasswordNotOffered,
            StepUpCoordinator.PasswordRequiredCode => PasswordRequired,
            StepUpCoordinator.UserVerificationRequiredCode => UserVerificationRequired,
            _ => Refused,
        },
    };
}

public sealed record StepUpOffer(IReadOnlyList<string> Methods, string? ErrorCode)
{
    public bool OffersTotp => Methods.Contains("totp");

    public bool OffersBackupCode => Methods.Contains("backup_code");

    public bool OffersPasskey => Methods.Contains("webauthn");

    public bool OffersPassword => Methods.Contains("password");

    public bool OffersAnyCode => OffersTotp || OffersBackupCode;
}

public sealed class StepUpCoordinator(
    IAuthApiClient authApiClient,
    ISessionService sessionService,
    ChallengeBinding challengeBinding,
    IPasskeyAuthenticator authenticator)
{
    public const string UnreachableCode = "unreachable";

    public const string PasskeyUnavailableCode = "no_credential_provider";

    public const string AnswerRequiredCode = "answer_required";

    public const string RefusedCode = "step_up_refused";

    public const string NoMethodsCode = "no_methods";

    public const string ProviderOnlyCode = "provider_only";

    public const string PasswordNotOfferedCode = "password_not_offered";

    public const string PasswordRequiredCode = "password_required";

    private const string PasswordMethod = "password";

    private const string ProviderMethod = "provider";

    private static readonly string[] AnswerableHere = ["totp", "backup_code", "webauthn"];

    private static string? DiagnoseOffer(IReadOnlyList<string> availableMethods)
    {
        if (availableMethods.Count == 0)
        {
            return NoMethodsCode;
        }

        if (!availableMethods.Any(AnswerableHere.Contains)
            && !availableMethods.Contains(PasswordMethod)
            && availableMethods.Contains(ProviderMethod))
        {
            return ProviderOnlyCode;
        }

        return null;
    }

    public const string UserVerificationRequiredCode = "user_verification_required";

    private const string UserVerificationRequiredDetail = "user_verification_required";

    internal static string WireNameFor(StepUpPurpose purpose) => purpose switch
    {
        StepUpPurpose.DisableTwoFactor => "disable_2fa",
        StepUpPurpose.RevokeCredential => "revoke_credential",
        StepUpPurpose.RegenerateBackupCodes => "regenerate_backup_codes",
        StepUpPurpose.AddFactor => "add_factor",
        StepUpPurpose.CreatePassword => "create_password",

        _ => throw new ArgumentOutOfRangeException(nameof(purpose), purpose, null),
    };

    public async Task<StepUpOffer> ReadOfferAsync(
        StepUpPurpose purpose, CancellationToken cancellationToken = default)
    {
        var verifier = challengeBinding.Mint();
        try
        {
            var begin = await authApiClient.BeginStepUpAsync(
                sessionService.BaseUrl,
                new StepUpBeginRequest(WireNameFor(purpose)) { BindingVerifier = verifier },
                cancellationToken);

            return new StepUpOffer(begin.AvailableMethods, DiagnoseOffer(begin.AvailableMethods));
        }
        catch (ApiException)
        {
            return new StepUpOffer([], RefusedCode);
        }
        catch (HttpRequestException)
        {
            return new StepUpOffer([], UnreachableCode);
        }
        finally
        {
            challengeBinding.Clear();
        }
    }

    public bool CanAnswerWithPasskey => authenticator.IsSupported;

    public Task<StepUpResult> ConfirmWithBackupCodeAsync(
        StepUpPurpose purpose, string backupCode, CancellationToken cancellationToken = default) =>
        ConfirmWithCodeAsync(purpose, totp: null, backupCode: backupCode, cancellationToken);

    public Task<StepUpResult> ConfirmWithTotpAsync(
        StepUpPurpose purpose, string totp, CancellationToken cancellationToken = default) =>
        ConfirmWithCodeAsync(purpose, totp: totp, backupCode: null, cancellationToken);

    public async Task<StepUpResult> ConfirmWithPasswordAsync(
        StepUpPurpose purpose, string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(password))
        {
            return new StepUpResult(StepUpStatus.Refused, null, AnswerRequiredCode);
        }

        var verifier = challengeBinding.Mint();
        try
        {
            var baseUrl = sessionService.BaseUrl;

            var begin = await authApiClient.BeginStepUpAsync(
                baseUrl,
                new StepUpBeginRequest(WireNameFor(purpose)) { BindingVerifier = verifier },
                cancellationToken);

            if (DiagnoseOffer(begin.AvailableMethods) is { } offerProblem)
            {
                return new StepUpResult(StepUpStatus.Refused, null, offerProblem);
            }

            if (!begin.AvailableMethods.Contains(PasswordMethod))
            {
                return new StepUpResult(StepUpStatus.Refused, null, PasswordNotOfferedCode);
            }

            var verified = await authApiClient.VerifyStepUpPasswordAsync(
                baseUrl,
                new StepUpVerifyRequest(begin.ChallengeToken) { BindingVerifier = verifier, Password = password },
                cancellationToken);

            return new StepUpResult(StepUpStatus.Confirmed, verified.StepUpToken, null);
        }
        catch (ApiException)
        {
            return new StepUpResult(StepUpStatus.Refused, null, RefusedCode);
        }
        catch (HttpRequestException)
        {
            return new StepUpResult(StepUpStatus.Refused, null, UnreachableCode);
        }
        finally
        {
            challengeBinding.Clear();
        }
    }

    public async Task<StepUpResult> ConfirmWithPasskeyAsync(
        StepUpPurpose purpose, CancellationToken cancellationToken = default)
    {
        if (!authenticator.IsSupported)
        {
            return new StepUpResult(StepUpStatus.Refused, null, PasskeyUnavailableCode);
        }

        var verifier = challengeBinding.Mint();
        try
        {
            var baseUrl = sessionService.BaseUrl;

            StepUpBeginResponse begin;
            WebAuthnBeginAssertionResponse options;
            try
            {
                begin = await authApiClient.BeginStepUpAsync(
                    baseUrl,
                    new StepUpBeginRequest(WireNameFor(purpose)) { BindingVerifier = verifier },
                    cancellationToken);

                options = await authApiClient.BeginStepUpWebAuthnAssertionAsync(
                    baseUrl,
                    new WebAuthnBeginAssertionRequest(begin.ChallengeToken) { BindingVerifier = verifier },
                    cancellationToken);
            }
            catch (ApiException)
            {
                return new StepUpResult(StepUpStatus.Refused, null, RefusedCode);
            }
            catch (HttpRequestException)
            {
                return new StepUpResult(StepUpStatus.Refused, null, UnreachableCode);
            }

            var assertion = await authenticator.GetAssertionAsync(options.OptionsJson, cancellationToken);
            switch (assertion.Outcome)
            {
                case PasskeyOutcome.Cancelled:
                    return new StepUpResult(StepUpStatus.Cancelled, null, null);
                case PasskeyOutcome.Unavailable:
                    return new StepUpResult(StepUpStatus.Refused, null, PasskeyUnavailableCode);
                case PasskeyOutcome.Failed:
                    return new StepUpResult(StepUpStatus.Refused, null, RefusedCode);
            }

            if (string.IsNullOrWhiteSpace(assertion.ResponseJson))
            {
                return new StepUpResult(StepUpStatus.Refused, null, RefusedCode);
            }

            try
            {
                var verified = await authApiClient.VerifyStepUpWebAuthnAssertionAsync(
                    baseUrl,
                    new WebAuthnVerifyAssertionRequest(options.ChallengeToken, assertion.ResponseJson)
                    {
                        BindingVerifier = verifier,
                    },
                    cancellationToken);

                return new StepUpResult(StepUpStatus.Confirmed, verified.StepUpToken, null);
            }
            catch (ApiException ex) when (ex.Message == UserVerificationRequiredDetail)
            {
                return new StepUpResult(StepUpStatus.Refused, null, UserVerificationRequiredCode);
            }
            catch (ApiException)
            {
                return new StepUpResult(StepUpStatus.Refused, null, RefusedCode);
            }
            catch (HttpRequestException)
            {
                return new StepUpResult(StepUpStatus.Refused, null, UnreachableCode);
            }
        }
        finally
        {
            challengeBinding.Clear();
        }
    }

    private async Task<StepUpResult> ConfirmWithCodeAsync(
        StepUpPurpose purpose, string? totp, string? backupCode, CancellationToken cancellationToken)
    {
        var answer = (totp ?? backupCode)?.Trim();
        if (string.IsNullOrEmpty(answer))
        {
            return new StepUpResult(StepUpStatus.Refused, null, AnswerRequiredCode);
        }

        var verifier = challengeBinding.Mint();
        try
        {
            var baseUrl = sessionService.BaseUrl;

            var begin = await authApiClient.BeginStepUpAsync(
                baseUrl,
                new StepUpBeginRequest(WireNameFor(purpose)) { BindingVerifier = verifier },
                cancellationToken);

            if (DiagnoseOffer(begin.AvailableMethods) is { } offerProblem)
            {
                return new StepUpResult(StepUpStatus.Refused, null, offerProblem);
            }

            if (!begin.AvailableMethods.Any(AnswerableHere.Contains)
                && begin.AvailableMethods.Contains(PasswordMethod))
            {
                return new StepUpResult(StepUpStatus.Refused, null, PasswordRequiredCode);
            }

            var verified = await authApiClient.VerifyStepUpAsync(
                baseUrl,
                new StepUpVerifyRequest(
                    begin.ChallengeToken,
                    Totp: totp is null ? null : answer,
                    BackupCode: totp is null ? answer : null)
                {
                    BindingVerifier = verifier,
                },
                cancellationToken);

            return new StepUpResult(StepUpStatus.Confirmed, verified.StepUpToken, null);
        }
        catch (ApiException)
        {
            return new StepUpResult(StepUpStatus.Refused, null, RefusedCode);
        }
        catch (HttpRequestException)
        {
            return new StepUpResult(StepUpStatus.Refused, null, UnreachableCode);
        }
        finally
        {
            challengeBinding.Clear();
        }
    }
}
