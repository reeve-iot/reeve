using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcRolesClaimNameTests
{
    [Fact]
    public void The_handler_really_does_rewrite_the_roles_claim()
    {
        var principal = TokenPrincipalFactory.ValidatedPrincipal("roles", ["Administrator"]);

        principal.FindAll("roles").Should().BeEmpty("the wire name does not survive the inbound map");
        principal.FindAll(ClaimTypes.Role).Should().ContainSingle().Which.Value.Should().Be("Administrator");
    }

    [Fact]
    public void Roles_claim_named_roles_is_read()
    {
        var principal = TokenPrincipalFactory.ValidatedPrincipal("roles", ["Administrator", "Power User"]);

        OidcBackchannelClient.ReadIdpRoles(principal, "roles")
            .Should().Equal("Administrator", "Power User");
    }

    [Fact]
    public void Roles_claim_named_role_is_read()
    {
        var principal = TokenPrincipalFactory.ValidatedPrincipal("role", ["Administrator"]);

        OidcBackchannelClient.ReadIdpRoles(principal, "role").Should().Equal("Administrator");
    }

    [Fact]
    public void Roles_claim_outside_the_map_still_works()
    {
        var principal = TokenPrincipalFactory.ValidatedPrincipal("reeve_roles", ["Administrator", "Wizard"]);

        OidcBackchannelClient.ReadIdpRoles(principal, "reeve_roles")
            .Should().Equal("Administrator", "Wizard");
    }

    [Fact]
    public void A_principal_built_without_the_inbound_map_is_read_under_the_wire_name()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("roles", "Administrator"),
            new Claim("roles", "Wizard"),
        ]));

        OidcBackchannelClient.ReadIdpRoles(principal, "roles").Should().Equal("Administrator", "Wizard");
    }

    [Fact]
    public void The_configured_claim_does_not_inherit_the_other_mapped_claims_values()
    {
        var principal = TokenPrincipalFactory.ValidatedPrincipal(
            claims: new Dictionary<string, object>
            {
                ["roles"] = new[] { "Administrator" },
                ["role"] = new[] { "Wizard" },
            });

        OidcBackchannelClient.ReadIdpRoles(principal, "roles").Should().Equal("Administrator");
        OidcBackchannelClient.ReadIdpRoles(principal, "role").Should().Equal("Wizard");
    }

    [Fact]
    public void An_absent_claim_yields_nothing()
    {
        var principal = TokenPrincipalFactory.ValidatedPrincipal(null, []);

        OidcBackchannelClient.ReadIdpRoles(principal, "roles").Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void No_configured_claim_name_yields_nothing(string? rolesClaimName)
    {
        var principal = TokenPrincipalFactory.ValidatedPrincipal("roles", ["Administrator"]);

        OidcBackchannelClient.ReadIdpRoles(principal, rolesClaimName).Should().BeEmpty();
    }

    [Fact]
    public void Repeated_values_are_collapsed()
    {
        var principal = TokenPrincipalFactory.ValidatedPrincipal("roles", ["Administrator", "Administrator"]);

        OidcBackchannelClient.ReadIdpRoles(principal, "roles").Should().Equal("Administrator");
    }
}

internal static class TokenPrincipalFactory
{
    private static readonly SymmetricSecurityKey SigningKey =
        new("oidc-roles-claim-name-tests-signing-key-0123456789abcdef"u8.ToArray());

    public static ClaimsPrincipal ValidatedPrincipal(string? claimName, IReadOnlyList<string> values)
    {
        var claims = new Dictionary<string, object>();
        if (claimName is not null)
        {
            claims[claimName] = values.ToArray();
        }

        return ValidatedPrincipal(claims);
    }

    public static ClaimsPrincipal ValidatedPrincipal(IReadOnlyDictionary<string, object> claims)
    {
        var payload = new Dictionary<string, object>(claims) { ["sub"] = "subject-123" };

        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://idp.example.com/",
            Audience = "reeve-client",
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
            Claims = payload,
        });

        return new JwtSecurityTokenHandler().ValidateToken(
            token,
            new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = "https://idp.example.com/",
                ValidateAudience = true,
                ValidAudience = "reeve-client",
                IssuerSigningKey = SigningKey,
                ValidateIssuerSigningKey = true,
                RequireSignedTokens = true,
                ValidateLifetime = true,
                NameClaimType = ClaimTypes.Name,
            },
            out _);
    }
}
