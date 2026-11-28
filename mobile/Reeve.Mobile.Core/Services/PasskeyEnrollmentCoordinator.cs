using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public enum PasskeyEnrollmentStatus
{
    Enrolled,

    Cancelled,

    Unavailable,

    NotConfigured,

    AlreadyRegistered,

    Rejected,
}

public sealed record PasskeyEnrollmentResult(
    PasskeyEnrollmentStatus Status,
    WebAuthnCredentialResponse? Credential,
    string? ErrorCode)
{
    public string? Message => PasskeyEnrollmentCopy.For(Status, ErrorCode);

    public IReadOnlyList<string> BackupCodes { get; init; } = [];

    public bool CodesNotShown { get; init; }
}

public static class PasskeyEnrollmentCopy
{
    public const string NoCredentialProvider =
        "This phone cannot create a passkey — no passkey provider is set up on it. You can still sign in with a code from your authenticator app.";

    public const string NotConfigured =
        "This Reeve server has not been set up to accept passkeys. Nothing is wrong with your account or your phone — whoever runs the server can turn passkeys on. Until then, use a code from your authenticator app.";

    public const string ServerUnavailable =
        "The server did not answer. Check your connection and try again in a moment.";

    public const string OriginNotAllowed =
        "The server does not recognise this build of the app, so it will not accept a passkey created here. Install the official release build, or ask whoever runs the server to allow this one.";

    public const string FriendlyNameRequired =
        "Give the passkey a name, so you can tell it apart from the others later.";

    public const string ExpiredChallenge =
        "That took too long and the request expired. Start again.";

    public const string RateLimited =
        "Too many attempts. Wait a minute, then try again.";

    public const string NotSignedIn =
        "Your session has ended. Sign in again to add a passkey.";

    public const string AlreadyRegistered =
        "This phone is already registered on your account. A phone can only be added once — remove the existing passkey first if you want to replace it.";

    public const string Failed =
        "The passkey could not be created. The likeliest reason is that this phone is already registered on your account — a phone can only be added once. Otherwise, try again, or keep using a code from your authenticator app.";

    public static string? For(PasskeyEnrollmentStatus status, string? errorCode) => status switch
    {
        PasskeyEnrollmentStatus.Enrolled => null,
        PasskeyEnrollmentStatus.Cancelled => null,
        PasskeyEnrollmentStatus.Unavailable => NoCredentialProvider,
        PasskeyEnrollmentStatus.NotConfigured => NotConfigured,
        PasskeyEnrollmentStatus.AlreadyRegistered => AlreadyRegistered,
        _ => errorCode switch
        {
            PasskeyEnrollmentCoordinator.ServerUnavailableCode => ServerUnavailable,
            PasskeyEnrollmentCoordinator.OriginNotAllowedCode => OriginNotAllowed,
            PasskeyEnrollmentCoordinator.FriendlyNameRequiredCode => FriendlyNameRequired,
            PasskeyEnrollmentCoordinator.ExpiredChallengeCode => ExpiredChallenge,
            PasskeyEnrollmentCoordinator.RateLimitedCode => RateLimited,
            PasskeyEnrollmentCoordinator.NotSignedInCode => NotSignedIn,
            _ => Failed,
        },
    };
}

public sealed class PasskeyEnrollmentCoordinator(
    IAuthApiClient authApiClient,
    ISessionService sessionService,
    IPasskeyAuthenticator authenticator)
{
    public const string NoCredentialProviderCode = "no_credential_provider";

    public const string AlreadyRegisteredCode = "already_registered";

    public const string ServerUnavailableCode = "server_unavailable";

    public const string NotConfiguredCode = "webauthn_not_configured";

    internal const string OriginNotAllowedCode = "origin_not_allowed";
    internal const string FriendlyNameRequiredCode = "friendly_name_required";
    internal const string ExpiredChallengeCode = "expired_challenge";
    internal const string RateLimitedCode = "rate_limited";
    internal const string NotSignedInCode = "not_signed_in";

    public const string UnrecognisedFailureCode = "enrollment_failed";

    public async Task<PasskeyEnrollmentResult> EnrollAsync(string friendlyName, string stepUpToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            return new PasskeyEnrollmentResult(PasskeyEnrollmentStatus.Rejected, null, FriendlyNameRequiredCode);
        }

        if (!authenticator.IsSupported)
        {
            return new PasskeyEnrollmentResult(PasskeyEnrollmentStatus.Unavailable, null, NoCredentialProviderCode);
        }

        var baseUrl = sessionService.BaseUrl;

        WebAuthnBeginEnrollmentResponse begin;
        try
        {
            begin = await authApiClient.BeginWebAuthnEnrollmentAsync(
                baseUrl,
                new WebAuthnBeginEnrollmentRequest(friendlyName.Trim()) { StepUpToken = stepUpToken },
                cancellationToken);
        }
        catch (ApiException exception)
        {
            return Refused(exception);
        }

        var created = await authenticator.CreateCredentialAsync(begin.OptionsJson, cancellationToken);
        switch (created.Outcome)
        {
            case PasskeyOutcome.Cancelled:
                return new PasskeyEnrollmentResult(PasskeyEnrollmentStatus.Cancelled, null, null);
            case PasskeyOutcome.Unavailable:
                return new PasskeyEnrollmentResult(
                    PasskeyEnrollmentStatus.Unavailable, null, created.Diagnostic ?? NoCredentialProviderCode);
            case PasskeyOutcome.AlreadyRegistered:
                return new PasskeyEnrollmentResult(
                    PasskeyEnrollmentStatus.AlreadyRegistered, null, created.Diagnostic ?? AlreadyRegisteredCode);

            case PasskeyOutcome.Failed:
                return new PasskeyEnrollmentResult(
                    PasskeyEnrollmentStatus.Rejected, null, created.Diagnostic ?? "authenticator_failed");
        }

        if (string.IsNullOrWhiteSpace(created.ResponseJson))
        {
            return new PasskeyEnrollmentResult(PasskeyEnrollmentStatus.Rejected, null, "empty_attestation");
        }

        try
        {
            var finished = await authApiClient.FinishWebAuthnEnrollmentAsync(
                baseUrl,
                new WebAuthnFinishEnrollmentRequest(begin.ChallengeToken, created.ResponseJson)
                {
                    StepUpToken = stepUpToken,
                },
                cancellationToken);

            var credential = new WebAuthnCredentialResponse(
                finished.Id,
                finished.FriendlyName,
                finished.Transports,
                finished.CreatedAt,
                finished.LastUsedAt,
                finished.AaGuid);

            return new PasskeyEnrollmentResult(PasskeyEnrollmentStatus.Enrolled, credential, null)
            {
                BackupCodes = finished.BackupCodes ?? [],
            };
        }
        catch (WriteUnconfirmedException)
        {
            return new PasskeyEnrollmentResult(PasskeyEnrollmentStatus.Enrolled, null, null) { CodesNotShown = true };
        }
        catch (ApiException exception)
        {
            return Refused(exception);
        }
    }

    private static PasskeyEnrollmentResult Refused(ApiException exception)
    {
        var detail = exception.Message?.Trim() ?? string.Empty;

        if (exception.StatusCode == 503)
        {
            return detail == NotConfiguredCode
                ? new PasskeyEnrollmentResult(PasskeyEnrollmentStatus.NotConfigured, null, NotConfiguredCode)
                : new PasskeyEnrollmentResult(PasskeyEnrollmentStatus.Rejected, null, ServerUnavailableCode);
        }

        if (exception.StatusCode == 401)
        {
            return new PasskeyEnrollmentResult(PasskeyEnrollmentStatus.Rejected, null, NotSignedInCode);
        }

        if (exception.StatusCode == 429)
        {
            return new PasskeyEnrollmentResult(PasskeyEnrollmentStatus.Rejected, null, RateLimitedCode);
        }

        var code = detail switch
        {
            OriginNotAllowedCode => OriginNotAllowedCode,
            FriendlyNameRequiredCode => FriendlyNameRequiredCode,
            RateLimitedCode => RateLimitedCode,

            ExpiredChallengeCode or "challenge_expired" => ExpiredChallengeCode,

            "attestation_invalid" => "attestation_invalid",
            "challenge_token_required" => "challenge_token_required",
            "attestation_response_required" => "attestation_response_required",

            _ => UnrecognisedFailureCode,
        };

        return new PasskeyEnrollmentResult(PasskeyEnrollmentStatus.Rejected, null, code);
    }
}
