using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Authentication;

public sealed class JwtTokenService(IOptions<JwtOptions> options) : ITokenService
{
    private readonly JwtOptions jwtOptions = options.Value;
    private readonly JwtSecurityTokenHandler tokenHandler = new();

    public AccessTokenEnvelope IssueAccessToken(User user, IReadOnlyCollection<string> roles, IReadOnlyCollection<string> permissions, DateTimeOffset issuedAtUtc)
    {
        var expiresAtUtc = issuedAtUtc.AddMinutes(jwtOptions.AccessTokenLifetimeMinutes);
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.DisplayName),
            new(ClaimTypes.Upn, user.UserName),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType)
        };

        claims.AddRange(roles.Select(role => new Claim(AuthenticationConstants.RolesClaim, role)));
        claims.AddRange(permissions.Select(permission => new Claim(AuthenticationConstants.PermissionsClaim, permission)));

        return new AccessTokenEnvelope(CreateToken(claims, issuedAtUtc, expiresAtUtc), expiresAtUtc);
    }

    public BootstrapPasswordChangeTokenEnvelope IssueBootstrapPasswordChangeToken(User user, DateTimeOffset issuedAtUtc)
    {
        var expiresAtUtc = issuedAtUtc.AddMinutes(jwtOptions.BootstrapChangeTokenLifetimeMinutes);
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.BootstrapPasswordChangeTokenType)
        };

        return new BootstrapPasswordChangeTokenEnvelope(CreateToken(claims, issuedAtUtc, expiresAtUtc), expiresAtUtc);
    }

    public Guid ValidateBootstrapPasswordChangeToken(string token)
    {
        var principal = tokenHandler.ValidateToken(token, GetValidationParameters(), out _);
        var tokenType = principal.FindFirstValue(AuthenticationConstants.TokenTypeClaim);

        if (!string.Equals(tokenType, AuthenticationConstants.BootstrapPasswordChangeTokenType, StringComparison.Ordinal))
        {
            throw new SecurityTokenException("Unexpected token type.");
        }

        var subject = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue(JwtRegisteredClaimNames.Sub);
        if (!Guid.TryParse(subject, out var userId))
        {
            throw new SecurityTokenException("Token subject is invalid.");
        }

        return userId;
    }

    private string CreateToken(IEnumerable<Claim> claims, DateTimeOffset issuedAtUtc, DateTimeOffset expiresAtUtc)
    {
        var signingCredentials = new SigningCredentials(GetSecurityKey(), SecurityAlgorithms.HmacSha256);
        var jwt = new JwtSecurityToken(
            issuer: jwtOptions.Issuer,
            audience: jwtOptions.Audience,
            claims: claims,
            notBefore: issuedAtUtc.UtcDateTime,
            expires: expiresAtUtc.UtcDateTime,
            signingCredentials: signingCredentials);

        return tokenHandler.WriteToken(jwt);
    }

    private TokenValidationParameters GetValidationParameters()
    {
        return new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtOptions.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = GetSecurityKey(),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,
            NameClaimType = ClaimTypes.Name,
            RoleClaimType = AuthenticationConstants.RolesClaim
        };
    }

    private SymmetricSecurityKey GetSecurityKey()
    {
        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SigningKey));
    }
}
