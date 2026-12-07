namespace Reeve.Contracts;

public static class PatAuthenticationDefaults
{
    public const string SchemeName = "Pat";
    public const string TokenPrefix = "pat_";

    /// <summary>Forwards Bearer pat_* requests to <see cref="SchemeName"/>, everything else to
    /// <see cref="SessionCookieDefaults.SchemeName"/> — one AuthenticationSchemes value so tests need only one replacement scheme.</summary>
    public const string CookieOrPatSchemeName = "CookieOrPat";
}

/// <summary>Claim names attached to the <see cref="System.Security.Claims.ClaimsPrincipal"/> on PAT auth.
/// Downstream code reads these instead of re-querying the DB.</summary>
public static class PatScopeClaims
{
    /// <summary>The PAT's row id (string-form of the Guid).</summary>
    public const string TokenIdClaim = "pat_token_id";
    /// <summary>The PAT's serialised scope JSON (canonical shape). Absent for full-access tokens.</summary>
    public const string ScopeJsonClaim = "pat_scope_json";
    /// <summary>The PAT's IP allowlist as a JSON array. Absent when no IP restriction is configured.</summary>
    public const string IpAllowlistJsonClaim = "pat_ip_allowlist_json";
}
