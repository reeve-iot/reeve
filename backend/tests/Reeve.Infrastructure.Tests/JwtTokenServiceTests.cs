using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Reeve.Domain.Entities;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests;

public sealed class JwtTokenServiceTests
{
    [Fact]
    public void IssueAccessToken_embeds_identity_role_and_permission_claims()
    {
        var tokenService = CreateService();
        var issuedAt = DateTimeOffset.UtcNow;
        var user = new User(Guid.NewGuid(), "admin", "Administrator", "admin@example.com", UserStatus.Active, true);

        var token = tokenService.IssueAccessToken(user, ["Administrator"], ["devices.view", "devices.control"], issuedAt);
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token.Token);

        token.ExpiresAtUtc.Should().Be(issuedAt.AddMinutes(15));
        jwt.Claims.Should().Contain(claim => claim.Type == ClaimTypes.NameIdentifier && claim.Value == user.Id.ToString());
        jwt.Claims.Should().Contain(claim => claim.Type == AuthenticationConstants.TokenTypeClaim && claim.Value == AuthenticationConstants.AccessTokenType);
        jwt.Claims.Should().Contain(claim => claim.Type == AuthenticationConstants.RolesClaim && claim.Value == "Administrator");
        jwt.Claims.Should().Contain(claim => claim.Type == AuthenticationConstants.PermissionsClaim && claim.Value == "devices.control");
    }

    [Fact]
    public void ValidateBootstrapPasswordChangeToken_returns_user_id_for_valid_token()
    {
        var tokenService = CreateService();
        var issuedAt = DateTimeOffset.UtcNow;
        var user = new User(Guid.NewGuid(), "admin", "Administrator", null, UserStatus.Active, true);
        var bootstrapToken = tokenService.IssueBootstrapPasswordChangeToken(user, issuedAt);

        var userId = tokenService.ValidateBootstrapPasswordChangeToken(bootstrapToken.Token);

        userId.Should().Be(user.Id);
        bootstrapToken.ExpiresAtUtc.Should().Be(issuedAt.AddMinutes(10));
    }

    [Fact]
    public void ValidateBootstrapPasswordChangeToken_throws_for_access_token()
    {
        var tokenService = CreateService();
        var user = new User(Guid.NewGuid(), "admin", "Administrator", null, UserStatus.Active, true);
        var accessToken = tokenService.IssueAccessToken(user, ["Administrator"], ["devices.view"], DateTimeOffset.UtcNow);
        var action = () => tokenService.ValidateBootstrapPasswordChangeToken(accessToken.Token);

        action.Should().Throw<SecurityTokenException>();
    }

    private static JwtTokenService CreateService()
    {
        return new JwtTokenService(Options.Create(new JwtOptions
        {
            Issuer = "Reeve.Tests",
            Audience = "Reeve.Tests.Clients",
            SigningKey = "test-signing-key-change-before-production-1234567890",
            AccessTokenLifetimeMinutes = 15,
            RefreshTokenLifetimeDays = 30,
            BootstrapChangeTokenLifetimeMinutes = 10
        }));
    }
}
