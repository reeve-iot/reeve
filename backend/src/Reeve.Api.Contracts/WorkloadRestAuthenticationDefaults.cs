using System;

namespace Reeve.Contracts;

/// <summary>Defaults for the <c>WorkloadRest</c> scheme, authenticated by an <c>rwt_</c> workload token. The
/// scheme AUTHENTICATES and self-scopes; the consent check that AUTHORIZES REST lives on the endpoint.</summary>
public static class WorkloadRestAuthenticationDefaults
{
    /// <summary>The authentication scheme name (parallels <see cref="PatAuthenticationDefaults.SchemeName"/>).</summary>
    public const string SchemeName = "WorkloadRest";

    /// <summary>The distinct workload-token prefix (never confusable with <c>pat_</c> or <c>shp_</c>).</summary>
    public const string TokenPrefix = "rwt_";

    /// <summary>Aggregate policy scheme routing <c>rwt_</c>, <c>pat_</c> and everything else to their handlers.
    /// Registered alongside the existing PAT scheme, which is left untouched so no existing policy re-routes.</summary>
    public const string CookieOrPatOrWorkloadRestSchemeName = "CookieOrPatOrWorkloadRest";

    /// <summary>Authorization policy for the self-scoped workload REST surface. It proves only "a valid workload
    /// token for instance X"; the consented <c>callsBackendRest</c> flag is enforced by the endpoint.</summary>
    public const string WorkloadRestSelfPolicy = "WorkloadRestSelf";

    /// <summary>The token-type claim value for a workload-REST principal. Distinct from the access-token type, so
    /// neither credential can ever satisfy the other's policy.</summary>
    public const string TokenType = "workload-rest";

    /// <summary>Selects the target scheme for an <c>Authorization</c> header value, shared by the DI forward
    /// selector and its test. Header-only by construction — never inspects the query string.</summary>
    public static string SelectScheme(string? authorizationHeader)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return SessionCookieDefaults.SchemeName;
        }

        var trimmed = authorizationHeader.AsSpan().TrimStart();
        const string bearer = "Bearer ";
        if (trimmed.Length <= bearer.Length)
        {
            return SessionCookieDefaults.SchemeName;
        }

        if (!trimmed[..bearer.Length].Equals(bearer.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return SessionCookieDefaults.SchemeName;
        }

        var value = trimmed[bearer.Length..].TrimStart();
        if (value.StartsWith(TokenPrefix.AsSpan(), StringComparison.Ordinal))
        {
            return SchemeName;
        }

        if (value.StartsWith(PatAuthenticationDefaults.TokenPrefix.AsSpan(), StringComparison.Ordinal))
        {
            return PatAuthenticationDefaults.SchemeName;
        }

        return SessionCookieDefaults.SchemeName;
    }
}

/// <summary>Claims attached when a request authenticates via <c>WorkloadRest</c>. The self-scoping endpoints read
/// the ids from these instead of a route or body id, so a sidecar can only ever address its own instance.</summary>
public static class WorkloadRestClaims
{
    /// <summary>The authenticating workload token's row id (string-form of the Guid) — for audit correlation.</summary>
    public const string TokenIdClaim = "workload_token_id";

    /// <summary>The bound workload instance id (string-form of the Guid) — the self-scope target.</summary>
    public const string InstanceIdClaim = "workload_instance_id";

    /// <summary>The owning plugin-instance id (string-form of the Guid) — the resource attribution key.</summary>
    public const string PluginInstanceIdClaim = "workload_plugin_instance_id";
}
