using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Reeve.Contracts;

/// <summary>Constants both clients read when rendering an authentication warning; live here rather than on a response record.</summary>
public static class AuthConstants
{
    /// <summary>At or below this many unused codes, clients raise the warning — early enough that the
    /// user still has codes left to act on it.</summary>
    public const int LowBackupCodeThreshold = 3;
}

/// <summary>A login request.</summary>
public sealed record LoginRequest(
    [Required] [StringLength(100)] string UserName,
    [Required] [StringLength(200, MinimumLength = 1)] string Password)
{
    /// <summary>The 2FA challenge binding: a client-minted random whose SHA-256 is retained server-side.
    /// Required when the account has 2FA.</summary>
    [StringLength(512)]
    public string? BindingVerifier { get; init; }
}

/// <summary>Represents the payload for OIDC PKCE flow.</summary>
public sealed record OidcPkcePayload(Guid ProviderId, string Nonce, string CodeVerifier, DateTimeOffset IssuedAtUtc)
{
    /// <summary>Base64url SHA-256 of the 2FA binding verifier, sealed in the signed cookie so it survives
    /// the IdP round trip without appearing in a URL. Null when the payload carries no challenge; the mint then refuses.</summary>
    public string? BindingChallenge { get; init; }
}

/// <summary>Represents a request to change the bootstrap password.</summary>
public sealed record ChangeBootstrapPasswordRequest([StringLength(256)] string CurrentPassword, [StringLength(256)] string NewPassword);

/// <summary>Self-service password change; the caller supplies their current password so the API can
/// re-verify identity first.</summary>
public sealed record ChangePasswordRequest([StringLength(256)] string CurrentPassword, [StringLength(256)] string NewPassword, [StringLength(256)] string ConfirmNewPassword);

/// <summary>Sets the first password on an account that only ever signed in via an identity provider.
/// The step-up token IS the re-authentication (there's no current password); nullable so it reaches the action and refuses with <c>step_up_required</c>, not a bare 400.</summary>
public sealed record CreatePasswordRequest([StringLength(256)] string NewPassword, [StringLength(256)] string ConfirmNewPassword)
{
    /// <summary>The step-up proof, minted for <c>create_password</c>. Redeemed immediately before the write.</summary>
    [StringLength(4096)]
    public string? StepUpToken { get; init; }
}

/// <summary>Represents a request to refresh an authentication token.</summary>
public sealed record RefreshTokenRequest([StringLength(4096)] string RefreshToken);

/// <summary>Represents a logout request.</summary>
public sealed record LogoutRequest();

/// <summary>Represents a request to initiate an OIDC challenge.</summary>
public sealed record OidcChallengeRequest(Guid ProviderId)
{
    /// <summary>See <see cref="LoginRequest.BindingVerifier"/>. Committed into the signed
    /// PKCE payload here; the challenge itself is not minted until the callback.</summary>
    [StringLength(512)]
    public string? BindingVerifier { get; init; }
}

/// <summary>Represents the response for an OIDC challenge.</summary>
public sealed record OidcChallengeResponse(Guid ProviderId, string AuthorizationUrl, string SignedPkcePayload, string State);

/// <summary>Represents the OIDC challenge response returned to the client.</summary>
public sealed record OidcChallengeClientResponse(Guid ProviderId, string AuthorizationUrl);

/// <summary>Shared vocabulary for the native (Android) OIDC flow — the backend and mobile app must
/// agree on the same two strings.</summary>
public static class NativeOidcDefaults
{
    /// <summary>The <c>client</c> value marking an <c>/oidc/start</c> request as native; anything else is
    /// rejected (the SPA uses <c>POST /oidc/challenge</c>).</summary>
    public const string NativeClient = "native";

    /// <summary>The native callback URI, matching the Android app's registered scheme — deliberately
    /// domain-independent so one APK works against every self-hosted install. Safe even if another app claims the same scheme: it carries only an opaque handoff, redeemable only with the binding verifier.</summary>
    public const string CallbackUri = "dev.reeve-iot.mobile://auth-callback";
}

/// <summary>The native callback's answer for an XHR that cannot follow a redirect to a non-HTTP(S)
/// scheme. One property, deliberately — this body is readable by any app claiming the scheme, so it carries only the opaque handoff, never a token or user data.</summary>
public sealed record OidcNativeRedirectResponse(string NativeRedirectUri);

/// <summary>Redeems a one-time native sign-in hand-off for a session cookie. <c>BindingVerifier</c> is
/// the pre-image of the bindingChallenge — held only by the app, so an intercepted hand-off is worthless. Both fields are <c>[Required]</c> so a missing one 400s instead of 500ing past validation.</summary>
public sealed record OidcNativeExchangeRequest(
    [Required] [StringLength(512)] string Handoff,
    [Required] [StringLength(512)] string BindingVerifier);

/// <summary>Represents the response after an OIDC callback.</summary>
public sealed record OidcCallbackResponse(
    CurrentUserResponse User,
    bool UserLinked,
    bool UserCreated,
    Guid? OidcProviderId = null,
    [property: JsonIgnore] string? IdpRefreshToken = null,
    [property: JsonIgnore] DateTimeOffset? IdpAccessTokenExpiresAt = null,
    string? TotpChallengeToken = null,
    IReadOnlyList<string>? AvailableMethods = null)
{
    /// <summary>True when the flow started as native (<c>?client=native</c>); the controller 302s to
    /// <see cref="NativeOidcDefaults.CallbackUri"/> instead of returning JSON.</summary>
    public bool NativeClient { get; init; }

    /// <summary>The one-time hand-off for a native flow — non-null on every native path, even mid-2FA
    /// (the challenge travels inside the ticket). Null when not native.</summary>
    public string? NativeHandoffToken { get; init; }
}

/// <summary>Available login options; <c>OidcProviders</c> exposes id + name only, so the anonymous
/// endpoint never discloses the raw issuer URL.</summary>
public sealed record LoginOptionsResponse(bool LocalLoginEnabled, IReadOnlyCollection<OidcProviderSummaryResponse> OidcProviders);

/// <summary>The internal login response. <see cref="AvailableMethods"/> lists enrolled MFA methods
/// for the method chooser; a client that does not read it defaults to TOTP.</summary>
public sealed record LoginResponse(
    bool RequiresPasswordChange,
    string? ChangePasswordToken,
    AuthSessionResponse? Session,
    string? TotpChallengeToken = null,
    IReadOnlyList<string>? AvailableMethods = null)
{
    /// <summary>ALWAYS FALSE here — see <see cref="LoginClientResponse.LowBackupCodes"/> for the real value.
    /// Disclosing this before a second factor is proved would help an attacker holding a stolen password.</summary>
    public bool LowBackupCodes { get; init; }
}

/// <summary>Represents an authentication session.</summary>
public sealed record AuthSessionResponse(
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAtUtc,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAtUtc,
    CurrentUserResponse User);

/// <summary>The currently authenticated user. <paramref name="Features"/> reflects deployment config
/// (not per-user grants) — optional; a missing value means "nothing extra enabled".</summary>
public sealed record CurrentUserResponse(
    Guid Id,
    string UserName,
    string DisplayName,
    string? Email,
    bool MustChangePassword,
    IReadOnlyCollection<string> Roles,
    IReadOnlyCollection<string> Permissions,
    ClientFeatureFlags? Features = null);

/// <summary>What the client may surface: deployment facts (MatterBridge, BabyMonitor), never user permissions.
/// New flags default <c>false</c> so an unset value hides the UI.</summary>
public sealed record ClientFeatureFlags(
    bool MatterBridge = false)
{
    /// <summary>Whether the deployment turns the baby monitor on (<c>BabyMonitor:Enabled</c>).</summary>
    public bool BabyMonitor { get; init; }

    /// <summary>The keys of the features whose configuration comes from the deployment and is read-only in the panel and the API.</summary>
    public IReadOnlyList<string> ManagedFeatures { get; init; } = [];

    /// <summary>Whether the deployment leaves the C# script block available (<c>Managed:Capabilities:CSharpScripting</c>, read when the host starts).
    /// Like every capability switch it defaults <c>true</c>, unlike the other flags, because a client that does not know the member must keep
    /// offering what it gates. A body property for the same reason as <see cref="ManagedFeatures"/>.</summary>
    public bool CSharpScripting { get; init; } = true;

    /// <summary>Whether the deployment leaves the plugin lifecycle available to the user (<c>Managed:Capabilities:PluginInstall</c>, read when the host starts):
    /// installing, updating and uninstalling a type, creating, deleting and enabling an instance, type permission grants, auto-update choices, workload update
    /// decisions, workload consent renewal and every change of a plugin pool. Defaults <c>true</c> like every capability switch.</summary>
    public bool PluginInstall { get; init; } = true;

    /// <summary>Whether the deployment lets a user consent to a workload spec that widens beyond the baseline (<c>Managed:Capabilities:PrivilegedInstall</c>, read when the host starts):
    /// privileged, Linux capabilities, host network, devices, host paths and network attachments; also force adoption and device discovery.
    /// Defaults <c>true</c> like every capability switch.</summary>
    public bool PrivilegedInstall { get; init; } = true;

    /// <summary>Whether the deployment lets a user add, edit, remove and sync repositories that do not come from a resource index, set or clear any repository's signing key, and write repository credentials
    /// (<c>Managed:Capabilities:CustomRepositories</c>, read when the host starts). Defaults <c>true</c> like every capability switch.</summary>
    public bool CustomRepositories { get; init; } = true;

    /// <summary>Whether the deployment lets a user run the day-2 workload commands that change resources, data or reconciliation: resources, volume size, parameters, relocate, orphan and retained-volume purge, switch to manual, observe-only,
    /// secret-reference approval, workload token rotate and revoke, the global reconciliation pause, restart, redeploy, scan, pause and resume, marking a retained volume handled, and deploying, updating, starting, stopping and removing an application other than a plugin pool (<c>Managed:Capabilities:WorkloadOperations</c>, read when the host starts). Defaults <c>true</c> like every capability switch.</summary>
    public bool WorkloadOperations { get; init; } = true;

    /// <summary>Whether the deployment lets a user restart a replica (the Restart button of the system Cluster tab) and switch or purge the object storage backend (<c>Managed:Capabilities:HostOperations</c>, read when the host starts). Defaults <c>true</c> like every capability switch.</summary>
    public bool HostOperations { get; init; } = true;

    /// <summary>Whether the deployment lets a signed-in user change how their own account signs in: password change and create, two-factor enrolment and removal, backup-code regeneration, passkey enrolment, rename and removal, and signing out every session (<c>Managed:Capabilities:AccountSelfService</c>, read when the host starts). Defaults <c>true</c> like every capability switch.</summary>
    public bool AccountSelfService { get; init; } = true;

    /// <summary>Whether the deployment lets a user create personal access tokens; listing and revoking stay open (<c>Managed:Capabilities:PersonalAccessTokens</c>, read when the host starts). Defaults <c>true</c> like every capability switch.</summary>
    public bool PersonalAccessTokens { get; init; } = true;

    /// <summary>Whether the deployment lets an administrator change users, roles, role assignments, external identity links, device and scene access grants, and clear a user's credentials, two-factor methods or personal access tokens; lists and details stay open (<c>Managed:Capabilities:UserManagement</c>, read when the host starts). Defaults <c>true</c> like every capability switch.</summary>
    public bool UserManagement { get; init; } = true;

    /// <summary>Whether the deployment lets a user reveal a stored secret value and browse a secret provider's paths and versions; binding a reference and the masked listings stay (<c>Managed:Capabilities:SecretReveal</c>, read when the host starts). Defaults <c>true</c> like every capability switch.</summary>
    public bool SecretReveal { get; init; } = true;

    /// <summary>Whether the deployment lets a user read the host log, on the system Cluster tab and <c>GET api/admin/diagnostics/logs</c> (<c>Managed:Capabilities:DiagnosticLogs</c>, read when the host starts). Defaults <c>true</c> like every capability switch.</summary>
    public bool DiagnosticLogs { get; init; } = true;

    /// <summary>Whether the deployment lets a user change the Matter bridge configuration and identity, open a commissioning window, remove a fabric and rotate the pairing code (<c>Managed:Capabilities:MatterPairing</c>, read when the host starts). Defaults <c>true</c> like every capability switch.</summary>
    public bool MatterPairing { get; init; } = true;

    /// <summary>Whether the deployment lets a user read and export the audit log (<c>Managed:Capabilities:AuditLog</c>, read when the host starts). Defaults <c>true</c> like every capability switch.</summary>
    public bool AuditLog { get; init; } = true;
}

/// <summary>Represents a user authenticated via OIDC.</summary>
public sealed record OidcAuthenticatedUser(
    string Subject,
    string? Email,
    bool EmailVerified,
    string? DisplayName,
    string? UserName,
    string? ProviderName,
    IReadOnlyCollection<string> IdpRoles)
{
    public OidcAuthenticatedUser(
        string Subject,
        string? Email,
        bool EmailVerified,
        string? DisplayName,
        string? UserName,
        string? ProviderName) : this(Subject, Email, EmailVerified, DisplayName, UserName, ProviderName, Array.Empty<string>())
    {
    }

    /// <summary>Whether the ID token carried <c>email_verified</c> at all, vs. carrying an explicit "no" —
    /// <see cref="EmailVerified"/> collapses both to <c>false</c>, but a trusted provider may only fill a silence, never override a denial.</summary>
    public bool EmailVerifiedClaimPresent { get; init; }
}
