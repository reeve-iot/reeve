using Reeve.Contracts;

namespace Reeve.Api.RateLimiting;

public static class PatAwarePartitionKeys
{
    public static string Resolve(HttpContext context)
    {
        var patTokenId = context.User.FindFirst(PatScopeClaims.TokenIdClaim)?.Value;
        if (!string.IsNullOrWhiteSpace(patTokenId))
        {
            return $"pat:{patTokenId}";
        }

        var userId = context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? context.User.FindFirst("sub")?.Value;
        if (!string.IsNullOrWhiteSpace(userId))
        {
            return $"user:{userId}";
        }

        return "anon";
    }
}
