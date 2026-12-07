using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <summary>Begins a WebAuthn enrolment. <see cref="StepUpToken"/> is required — peeked here and redeemed at
/// finish-enrolment, mirroring the revoke gate so a stolen session cannot silently add a new passkey.</summary>
public sealed record WebAuthnBeginEnrollmentRequest([StringLength(100)] [NoControlCharacters] string FriendlyName)
{
    [StringLength(512)]
    public string? StepUpToken { get; init; }
}

/// <summary>Response from begin-enrollment. <see cref="OptionsJson"/> is the verbatim JSON passed to
/// <c>navigator.credentials.create()</c> after parsing as <c>PublicKeyCredentialCreationOptions</c>.</summary>
public sealed record WebAuthnBeginEnrollmentResponse(string ChallengeToken, string OptionsJson);

/// <summary>Finishes a WebAuthn enrolment. <see cref="StepUpToken"/> is the same token begin-enrolment issued,
/// redeemed here (at the actual write) so a cancelled or refused attestation doesn't cost the user their proof.</summary>
public sealed record WebAuthnFinishEnrollmentRequest([StringLength(4096)] string ChallengeToken, [UnboundedText("free-form JSON payload")] string AttestationResponseJson)
{
    [StringLength(512)]
    public string? StepUpToken { get; init; }
}

/// <summary>A stored credential. Public-key bytes never leave the host — not a field on this DTO.</summary>
public sealed record WebAuthnCredentialResponse(
    Guid Id,
    string FriendlyName,
    IReadOnlyList<string> Transports,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    Guid? AaGuid);

/// <summary>Response from finish-enrollment: <see cref="WebAuthnCredentialResponse"/> plus <see cref="BackupCodes"/>.
/// Codes are empty (never null) when the account already had unused ones — render the one-time sheet iff non-empty.</summary>
public sealed record WebAuthnFinishEnrollmentResponse(
    Guid Id,
    string FriendlyName,
    IReadOnlyList<string> Transports,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    Guid? AaGuid,
    IReadOnlyList<string> BackupCodes);

/// <summary>Renames a WebAuthn credential. The 100-char cap matches the column and <c>UserWebAuthnCredential.Rename</c>.</summary>
public sealed record WebAuthnRenameCredentialRequest([StringLength(100)] [NoControlCharacters] string FriendlyName);

/// <summary>Revokes one credential; requires <see cref="StepUpToken"/> (same gate as disabling 2FA — removing
/// every credential leaves no factor). <see cref="CurrentPassword"/> is nullable so a password-less account isn't locked out of revoking a dead passkey.</summary>
public sealed record WebAuthnRevokeCredentialRequest([StringLength(256)] string? CurrentPassword)
{
    [StringLength(512)]
    public string? StepUpToken { get; init; }
}

/// <summary>Begins a login-time WebAuthn assertion. The challenge token is the one primary auth returned
/// in its <c>requires2Fa</c> response.</summary>
public sealed record WebAuthnBeginAssertionRequest([StringLength(4096)] string ChallengeToken)
{
    /// <summary>See <see cref="TotpLoginVerifyRequest.BindingVerifier"/>; required here too since begin-assertion
    /// returns the credential-id allow-list — without it a leaked token enumerates a victim's registered keys.</summary>
    [StringLength(512)]
    public string? BindingVerifier { get; init; }
}

/// <summary>Response from begin-assertion. <see cref="OptionsJson"/> is the verbatim JSON passed to <c>navigator.credentials.get()</c>.</summary>
public sealed record WebAuthnBeginAssertionResponse(string ChallengeToken, string OptionsJson);

/// <summary>Verifies an assertion. <see cref="AssertionResponseJson"/> is the verbatim JSON of the
/// browser's <c>navigator.credentials.get()</c> result.</summary>
public sealed record WebAuthnVerifyAssertionRequest([StringLength(4096)] string ChallengeToken, [UnboundedText("free-form JSON payload")] string AssertionResponseJson)
{
    /// <summary>See <see cref="TotpLoginVerifyRequest.BindingVerifier"/>.</summary>
    [StringLength(512)]
    public string? BindingVerifier { get; init; }
}

/// <summary>Response from <c>POST /api/admin/users/{userId}/webauthn/clear</c>.</summary>
public sealed record AdminClearWebAuthnResponse(int RevokedCount);

/// <summary>Client login response carrying the MFA method-chooser hint via <see cref="AvailableMethods"/>.
/// Clients that ignore unknown fields keep working.</summary>
public sealed record LoginClientResponse(
    bool RequiresPasswordChange,
    bool Requires2Fa,
    string? ChallengeToken,
    CurrentUserResponse? User,
    IReadOnlyList<string>? AvailableMethods)
{
    /// <summary>True when the account holds a confirmed second factor and at most
    /// <see cref="AuthConstants.LowBackupCodeThreshold"/> unused backup codes — computed once here so clients cannot disagree on "low".</summary>
    public bool LowBackupCodes { get; init; }
}
