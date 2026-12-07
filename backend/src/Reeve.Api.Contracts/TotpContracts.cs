using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts;

/// <summary>Response for POST /api/users/me/2fa/enroll</summary>
public sealed record TotpEnrollClientResponse(string Secret, string QrCodeUrl, IReadOnlyList<string> BackupCodes);

/// <summary>Body for <c>POST /api/users/me/2fa/enroll</c>. <see cref="StepUpToken"/> is nullable so a
/// client sending nothing gets <c>step_up_required</c> instead of an opaque 400 (older shipped clients do); it is still REQUIRED because this endpoint hands back TEN BACKUP CODES, themselves login credentials.</summary>
public sealed record TotpEnrollRequest
{
    [StringLength(512)]
    public string? StepUpToken { get; init; }
}

/// <summary><see cref="StepUpToken"/> is REQUIRED and is the SAME token enrol carried: enrol PEEKS, this call
/// REDEEMS, so the two-call ceremony costs one step-up.</summary>
public sealed record TotpVerifyEnrollmentRequest([StringLength(16)] string Totp)
{
    [StringLength(512)]
    public string? StepUpToken { get; init; }
}

/// <summary>Login response variant when TOTP 2FA is required.</summary>
public sealed record TotpChallengeResponse(string Status, string ChallengeToken);

/// <summary>Request for POST /api/auth/2fa/verify</summary>
public sealed record TotpLoginVerifyRequest([StringLength(4096)] string ChallengeToken, [StringLength(16)] string? Totp = null, [StringLength(64)] string? BackupCode = null)
{
    /// <summary>The raw binding verifier minted before this challenge was requested, compared in constant time
    /// BEFORE any attempt is consumed. Absent or wrong ⇒ 401 <c>challenge_expired</c>.</summary>
    [StringLength(512)]
    public string? BindingVerifier { get; init; }
}

/// <summary><see cref="StepUpToken"/> is REQUIRED — a saved browser password alone must not turn 2FA off.
/// <see cref="CurrentPassword"/> is nullable so model binding cannot [Required] it on a password-less account.</summary>
public sealed record TotpDisableRequest([StringLength(256)] string? CurrentPassword)
{
    [StringLength(512)]
    public string? StepUpToken { get; init; }
}

/// <summary>Same rules as <see cref="TotpDisableRequest"/>. Regeneration destroys the sheet the user may have
/// written down, and it is the only route to a replacement for a password-less account.</summary>
public sealed record BackupCodeRegenerateRequest([StringLength(256)] string? CurrentPassword)
{
    [StringLength(512)]
    public string? StepUpToken { get; init; }
}

/// <summary>The ten RAW replacement codes: the ONLY moment they exist outside an Argon2id hash. Nothing may
/// log, audit or persist this body.</summary>
public sealed record BackupCodeRegenerateResponse(IReadOnlyList<string> BackupCodes);

/// <summary>Response for GET /api/users/me/2fa/status</summary>
public sealed record TotpStatusClientResponse(
    bool Enrolled,
    bool Confirmed,
    DateTimeOffset? ConfirmedAt,
    DateTimeOffset? LastUsedAt,
    int RemainingBackupCodes)
{
    /// <summary>Whether signing in will demand a second factor — the only member here making an ACCOUNT-wide
    /// claim. TRAP: <c>Confirmed</c> above is TOTP and only TOTP, so gating account-wide copy on it is wrong.</summary>
    public bool TwoFactorEnabled { get; init; }

    /// <summary>How many non-revoked passkeys the account holds. Zero is a fact, not an absence.</summary>
    public int ActivePasskeys { get; init; }

    /// <summary>Whether the account holds a LOCAL PASSWORD. A RENDERING hint only — <c>false</c> means "do not
    /// render Current password as required"; the server re-derives the same fact at each door regardless.</summary>
    public bool HasPassword { get; init; }
}

/// <summary>The single-use reset token and its expiry. The caller embeds <see cref="Token"/> in a
/// <c>/api/auth/2fa/reset/{token}</c> URL and delivers it to the locked-out user.</summary>
public sealed record AdminTotpResetLinkResponse(string Token, DateTimeOffset ExpiresAt);

/// <summary>Confirms 2FA was cleared; the user can now log in without a TOTP code.</summary>
public sealed record TotpResetRedeemResponse(string Status = "2fa_cleared");
