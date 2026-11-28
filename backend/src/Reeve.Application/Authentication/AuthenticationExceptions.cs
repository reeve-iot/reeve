namespace Reeve.Application.Authentication;

public sealed class InvalidCredentialsException : Exception
{
    public InvalidCredentialsException() : base("The supplied credentials are invalid.")
    {
    }
}

public sealed class NoLocalCredentialException : Exception
{
    public NoLocalCredentialException()
        : base("The account has no password to change.")
    {
    }
}

public sealed class PasswordAlreadySetException : Exception
{
    public PasswordAlreadySetException()
        : base("The account already has a password.")
    {
    }
}

public sealed class InvalidBootstrapPasswordChangeTokenException : Exception
{
    public InvalidBootstrapPasswordChangeTokenException() : base("The bootstrap password change token is invalid or expired.")
    {
    }
}

public sealed class BootstrapPasswordChangeNotRequiredException : Exception
{
    public BootstrapPasswordChangeNotRequiredException() : base("The account does not require a bootstrap password change.")
    {
    }
}

public sealed class InvalidRefreshTokenException : Exception
{
    public InvalidRefreshTokenException() : base("The refresh token is invalid or expired.")
    {
    }
}

public sealed class OidcProviderNotFoundException : Exception
{
    public OidcProviderNotFoundException() : base("The requested OIDC provider was not found or is disabled.")
    {
    }
}

public sealed class InvalidOidcStateException : Exception
{
    public InvalidOidcStateException() : base("The OIDC state parameter is invalid or expired.")
    {
    }
}

public sealed class InvalidOidcCallbackException : Exception
{
    public InvalidOidcCallbackException(string message) : base(message)
    {
    }
}

public sealed class OidcRefreshTokenRejectedException : Exception
{
    public OidcRefreshTokenRejectedException(string message) : base(message)
    {
    }
}

public sealed class LocalLoginDisabledException : Exception
{
    public LocalLoginDisabledException() : base("Standard login is disabled. Please use OIDC sign-in.")
    {
    }
}

public sealed class LoginAddressBlockedException : Exception
{
    public LoginAddressBlockedException(TimeSpan retryAfter) : base("Too many failed sign-in attempts from this address. Try again later.")
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan RetryAfter { get; }
}

public sealed class TotpAlreadyEnrolledException : Exception
{
    public TotpAlreadyEnrolledException() : base("TOTP 2FA is already enrolled. Disable it first before re-enrolling.")
    {
    }
}

public sealed class TotpNotEnrolledException : Exception
{
    public TotpNotEnrolledException() : base("TOTP 2FA is not enrolled for this account.")
    {
    }
}

public sealed class TotpEnrollmentNotConfirmedException : Exception
{
    public TotpEnrollmentNotConfirmedException() : base("The TOTP enrollment has not been confirmed. Please verify with your authenticator app first.")
    {
    }
}

public sealed class TotpChallengeExpiredException : Exception
{
    public TotpChallengeExpiredException() : base("The 2FA challenge has expired. Please log in again.")
    {
    }
}

public sealed class TotpRateLimitedException : Exception
{
    public TotpRateLimitedException() : base("Too many failed 2FA attempts. Please log in again.")
    {
    }
}

public sealed class TotpLockedException : Exception
{
    public TotpLockedException(TimeSpan retryAfter) : base("Too many wrong authenticator codes for this account. Try again later, or use a backup code or a security key.")
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan RetryAfter { get; }
}

public sealed class TotpWrongCodeException : Exception
{
    public TotpWrongCodeException() : base("The 2FA code is incorrect.")
    {
    }
}

public sealed class TotpBackupCodeInvalidException : Exception
{
    public TotpBackupCodeInvalidException() : base("The backup code is invalid or has already been used.")
    {
    }
}

public sealed class WebAuthnVerificationException : Exception
{
    public const string UserVerificationRequiredReason = "user_verification_required";

    public WebAuthnVerificationException(string reason, string? message = null)
        : base(message ?? $"WebAuthn verification failed: {reason}.")
    {
        Reason = reason;
    }

    public string Reason { get; }
}

public sealed class WebAuthnNotConfiguredException : Exception
{
    public WebAuthnNotConfiguredException() : base("WebAuthn is not configured. Set Authentication:WebAuthn:RpId.")
    {
    }
}

public sealed class WebAuthnCredentialNotFoundException : Exception
{
    public WebAuthnCredentialNotFoundException() : base("The WebAuthn credential was not found.")
    {
    }
}

public sealed class TotpResetTokenInvalidException : Exception
{
    public TotpResetTokenInvalidException() : base("The TOTP reset token is invalid, expired, or already used.")
    {
    }
}

public sealed class NoConfirmedSecondFactorException : InvalidOperationException
{
    public NoConfirmedSecondFactorException()
        : base("The account holds no confirmed second factor, so recovery codes cannot be minted.")
    {
    }
}

public sealed class StepUpRequiredException : Exception
{
    public StepUpRequiredException()
        : base("The step-up proof was no longer redeemable when the mutation was about to be applied.")
    {
    }
}

public sealed class TwoFactorBindingRequiredException : Exception
{
    public TwoFactorBindingRequiredException()
        : base("A binding verifier is required before a two-factor challenge can be issued.")
    {
    }
}
