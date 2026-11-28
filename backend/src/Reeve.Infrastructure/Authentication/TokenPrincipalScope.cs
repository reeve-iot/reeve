using System.Security.Claims;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Domain.Authorization;

namespace Reeve.Infrastructure.Authentication;

public static class TokenPrincipalScope
{
    public static bool IsToken(ClaimsPrincipal? principal) =>
        principal?.HasClaim(claim => claim.Type == PatScopeClaims.TokenIdClaim) == true;

    public static bool AllowsAllDevices(ClaimsPrincipal principal) =>
        TryReadScope(principal, out var scope) && (scope is null || scope.Devices.Mode == PatDeviceFilterMode.All);

    public static bool StandsInForOwner(ClaimsPrincipal principal) =>
        !IsToken(principal)
        || (TryReadScope(principal, out var scope)
            && (scope is null || scope is { Permissions.IsWildcard: true, Devices.Mode: PatDeviceFilterMode.All }));

    private static bool TryReadScope(ClaimsPrincipal principal, out PatScope? scope)
    {
        scope = null;
        var scopeJson = principal.FindFirst(PatScopeClaims.ScopeJsonClaim)?.Value;
        if (string.IsNullOrWhiteSpace(scopeJson)) return true;
        try
        {
            scope = PatScopeJson.TryParse(scopeJson);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
