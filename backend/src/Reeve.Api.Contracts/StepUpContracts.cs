using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts;

/// <summary>Opens a step-up challenge. Purpose is the wire spelling of StepUpPurpose (disable_2fa,
/// revoke_credential, regenerate_backup_codes); anything else is refused. Bound into the minted token so a token for the mildest action can't be reused for a stronger one.</summary>
public sealed record StepUpBeginRequest([StringLength(64)] string Purpose)
{
    /// <summary>Required — the server stores only a hash of this value and demands the raw value back
    /// at verify. Begin fails closed rather than handing out a challenge that can never be redeemed.</summary>
    [StringLength(512)]
    public string? BindingVerifier { get; init; }
}

/// <summary>The challenge to answer, plus the factors that can answer it — computed by the same rule
/// the login chooser uses, so a method that can only fail is never offered.</summary>
public sealed record StepUpBeginResponse(string ChallengeToken, IReadOnlyList<string> AvailableMethods)
{
    /// <summary>Why AvailableMethods is empty: no_forceable_provider or no_sign_in_method, null when
    /// there's something to offer.</summary>
    public string? NoMethodsReason { get; init; }
}

/// <summary>Answer to a step-up challenge. Exactly one of Totp/BackupCode is supplied; WebAuthn uses
/// the assertion endpoints instead.</summary>
public sealed record StepUpVerifyRequest(
    [StringLength(4096)] string ChallengeToken,
    [StringLength(16)] string? Totp = null,
    [StringLength(64)] string? BackupCode = null)
{
    /// <summary>The raw verifier committed at begin. Compared in constant time before any attempt is
    /// consumed; absent or wrong ⇒ 401 expired_challenge, same as the login doors.</summary>
    [StringLength(512)]
    public string? BindingVerifier { get; init; }

    /// <summary>Account password, accepted as a step-up answer only when the account has no second
    /// factor. Travels its own route so it draws a password door's rate-limit budget, not the ceremony's.</summary>
    [StringLength(256)]
    public string? Password { get; init; }
}

/// <summary>The minted step-up token. Single-use, five minutes, and good for one purpose only.</summary>
public sealed record StepUpVerifyResponse(string StepUpToken, DateTimeOffset ExpiresAt);

/// <summary>Opens the provider round trip for an existing challenge. Carries no provider id or purpose —
/// both are recovered server-side (from the challenge and the session's identity links) so a stolen cookie can't be used to choose either.</summary>
public sealed record StepUpProviderBeginRequest([StringLength(4096)] string ChallengeToken)
{
    /// <summary>The same raw verifier the challenge was minted against; not re-committed here since
    /// the challenge already carries the commitment.</summary>
    [StringLength(512)]
    public string? BindingVerifier { get; init; }
}

/// <summary>Where to send the browser. The signed PKCE payload is not here — it travels in an HttpOnly
/// cookie, so a script that can read this response still can't complete the exchange.</summary>
public sealed record StepUpProviderBeginResponse(string AuthorizationUrl);

/// <summary>What the client brings back from the IdP. State is the HMAC-signed envelope carrying the
/// user/purpose/challenge; the account is still resolved from the IdP's assertion, never this request.</summary>
public sealed record StepUpProviderCallbackRequest(
    [StringLength(4096)] string State,
    [StringLength(4096)] string? Code = null)
{
    /// <summary>The raw verifier the original challenge was bound to.</summary>
    [StringLength(512)]
    public string? BindingVerifier { get; init; }
}
