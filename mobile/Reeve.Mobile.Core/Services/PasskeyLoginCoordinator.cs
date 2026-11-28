using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public enum PasskeyLoginStatus
{
    SignedIn,

    Cancelled,

    Unavailable,

    Rejected,

    ChallengeSpent,

    PasswordChangeRequired,
}

public sealed record PasskeyLoginResult(PasskeyLoginStatus Status, string? ErrorCode)
{
    public bool LowBackupCodes { get; init; }
}

public sealed class PasskeyLoginCoordinator(ISessionService sessionService, IPasskeyAuthenticator authenticator)
{
    public const string UnsupportedDiagnostic = "credential_manager_unsupported";

    public const string UnexpectedErrorCode = "unexpected_error";

    public const string MissingChallengeTokenCode = "missing_challenge_token";

    public const string EmptyAssertionCode = "empty_assertion";

    public const string AuthenticatorFailedCode = "authenticator_failed";

    public const string NoSessionIssuedCode = "no_session_issued";

    private const string UnknownCredentialDetail = "unknown_credential";
    private const string NotConfiguredDetail = "webauthn_not_configured";
    private const string RateLimitedDetail = "rate_limited";

    private const string WebAuthnExpiredDetail = "expired_challenge";
    private const string TotpExpiredDetail = "challenge_expired";

    private const int TooManyRequestsStatusCode = 429;
    private const int MaxDetailLength = 64;

    public async Task<PasskeyLoginResult> SignInAsync(string challengeToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(challengeToken))
        {
            return new PasskeyLoginResult(PasskeyLoginStatus.Rejected, MissingChallengeTokenCode);
        }

        if (!authenticator.IsSupported)
        {
            return new PasskeyLoginResult(PasskeyLoginStatus.Unavailable, UnsupportedDiagnostic);
        }

        WebAuthnBeginAssertionResponse begin;
        try
        {
            begin = await sessionService.BeginPasskeyAsync(challengeToken, cancellationToken);
        }
        catch (ApiException exception)
        {
            return Classify(exception);
        }

        var assertion = await authenticator.GetAssertionAsync(begin.OptionsJson, cancellationToken);
        switch (assertion.Outcome)
        {
            case PasskeyOutcome.Cancelled:
                return new PasskeyLoginResult(PasskeyLoginStatus.Cancelled, null);

            case PasskeyOutcome.Unavailable:
                return new PasskeyLoginResult(PasskeyLoginStatus.Unavailable, assertion.Diagnostic ?? UnsupportedDiagnostic);

            case PasskeyOutcome.Failed:
                return new PasskeyLoginResult(PasskeyLoginStatus.Rejected, assertion.Diagnostic ?? AuthenticatorFailedCode);
        }

        if (string.IsNullOrWhiteSpace(assertion.ResponseJson))
        {
            return new PasskeyLoginResult(PasskeyLoginStatus.Rejected, EmptyAssertionCode);
        }

        try
        {
            var response = await sessionService.CompletePasskeyAsync(begin.ChallengeToken, assertion.ResponseJson, cancellationToken);

            if (response.RequiresPasswordChange || response.User?.MustChangePassword == true)
            {
                return new PasskeyLoginResult(PasskeyLoginStatus.PasswordChangeRequired, null);
            }

            return response.User is not null
                ? new PasskeyLoginResult(PasskeyLoginStatus.SignedIn, null)
                {
                    LowBackupCodes = response.LowBackupCodes,
                }
                : new PasskeyLoginResult(PasskeyLoginStatus.Rejected, NoSessionIssuedCode);
        }
        catch (ApiException exception)
        {
            return Classify(exception);
        }
    }

    private static PasskeyLoginResult Classify(ApiException exception)
    {
        var detail = Normalise(exception);

        switch (detail)
        {
            case UnknownCredentialDetail:
            case NotConfiguredDetail:
                return new PasskeyLoginResult(PasskeyLoginStatus.Unavailable, detail);

            case RateLimitedDetail:
            case WebAuthnExpiredDetail:
            case TotpExpiredDetail:
                return new PasskeyLoginResult(PasskeyLoginStatus.ChallengeSpent, detail);
        }

        if (exception.StatusCode == TooManyRequestsStatusCode)
        {
            return new PasskeyLoginResult(PasskeyLoginStatus.ChallengeSpent, detail);
        }

        return new PasskeyLoginResult(PasskeyLoginStatus.Rejected, detail);
    }

    private static string Normalise(ApiException exception)
    {
        var message = exception.Message?.Trim() ?? string.Empty;
        return IsDetailCode(message) ? message : UnexpectedErrorCode;
    }

    private static bool IsDetailCode(string value)
    {
        if (value.Length is 0 or > MaxDetailLength)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
            {
                return false;
            }
        }

        return true;
    }
}

public static class PasskeyErrorCopy
{
    public const string OriginNotAllowed =
        "This app build is not registered with your Reeve server, so the passkey was refused. "
        + "Ask your administrator to add this app's signature to the server's allowed origins.";

    public const string Unavailable =
        "Passkeys are not available on this phone. Use your authenticator app code instead.";

    public const string ChallengeSpent =
        "The sign-in request has expired. Sign in again.";

    public const string Generic =
        "Passkey sign-in did not work. Try again, or choose another method.";

    public static string Describe(PasskeyLoginResult result) => result.Status switch
    {
        PasskeyLoginStatus.SignedIn => string.Empty,
        PasskeyLoginStatus.Cancelled => string.Empty,
        PasskeyLoginStatus.PasswordChangeRequired => string.Empty,
        PasskeyLoginStatus.Unavailable => Unavailable,
        PasskeyLoginStatus.ChallengeSpent => ChallengeSpent,
        PasskeyLoginStatus.Rejected when string.Equals(result.ErrorCode, "origin_not_allowed", StringComparison.Ordinal)
            => OriginNotAllowed,
        _ => Generic,
    };
}
