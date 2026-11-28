using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.IntegrationTests;

internal sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public static Guid UserId { get; set; } = Guid.Parse("4f2ce8f8-6d42-4f57-a0f5-a0eb326af41e");
    public static string UserName { get; set; } = "integration-user";

    public static HashSet<string> ExcludedPermissions { get; } = [];

    public static bool AsPersonalAccessToken { get; set; }

    public static Guid PersonalAccessTokenId { get; set; } = Guid.NewGuid();

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (UserId == Guid.Empty)
        {
            return Task.FromResult(AuthenticateResult.Fail("No user ID set"));
        }

        var authHeader = Request.Headers.Authorization.ToString();
        if (!string.IsNullOrEmpty(authHeader))
        {
            var trimmed = authHeader.AsSpan().TrimStart();
            const string bearer = "Bearer ";
            if (trimmed.Length > bearer.Length &&
                trimmed[..bearer.Length].Equals(bearer.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                var value = trimmed[bearer.Length..].TrimStart();
                if (value.StartsWith("pat_".AsSpan(), StringComparison.Ordinal))
                {
                    return Task.FromResult(AuthenticateResult.NoResult());
                }
            }
        }

        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, UserId.ToString()),
            new Claim(ClaimTypes.Name, UserName),
            new Claim(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType)
        };

        if (AsPersonalAccessToken) claims.Add(new Claim(Reeve.Contracts.PatScopeClaims.TokenIdClaim, PersonalAccessTokenId.ToString()));

        foreach (var permission in PermissionCodes.All)
        {
            if (!ExcludedPermissions.Contains(permission))
            {
                claims.Add(new Claim(AuthenticationConstants.PermissionsClaim, permission));
            }
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
