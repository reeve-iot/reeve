using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcIdTokenSigningKeyTests
{
    private const string Issuer = "https://idp.example.com/";
    private const string ClientId = "reeve-client";

    [Fact]
    public void A_token_signed_by_an_expired_certificate_is_accepted()
    {
        using var certificate = SelfSigned(notBefore: -400, notAfter: -2);

        var principal = Validate(IdToken(certificate), certificate);

        principal.FindFirstValue(ClaimTypes.NameIdentifier).Should().Be("subject-123");
    }

    [Fact]
    public void A_token_signed_by_a_certificate_that_is_not_yet_valid_is_accepted()
    {
        using var certificate = SelfSigned(notBefore: 1, notAfter: 400);

        var principal = Validate(IdToken(certificate), certificate);

        principal.FindFirstValue(ClaimTypes.NameIdentifier).Should().Be("subject-123");
    }

    [Fact]
    public void A_token_signed_by_a_key_outside_the_published_key_set_is_rejected()
    {
        using var published = SelfSigned(notBefore: -10, notAfter: 400);
        using var attacker = SelfSigned(notBefore: -10, notAfter: 400);

        var validate = () => Validate(IdToken(attacker), published);

        validate.Should().Throw<SecurityTokenSignatureKeyNotFoundException>();
    }

    [Fact]
    public void An_expired_token_is_rejected()
    {
        using var certificate = SelfSigned(notBefore: -400, notAfter: -2);

        var validate = () => Validate(IdToken(certificate, expires: DateTime.UtcNow.AddMinutes(-10)), certificate);

        validate.Should().Throw<SecurityTokenExpiredException>();
    }

    [Fact]
    public void A_token_minted_for_another_audience_is_rejected()
    {
        using var certificate = SelfSigned(notBefore: -400, notAfter: -2);

        var validate = () => Validate(IdToken(certificate, audience: "someone-elses-client"), certificate);

        validate.Should().Throw<SecurityTokenInvalidAudienceException>();
    }

    [Fact]
    public void A_token_from_another_issuer_is_rejected()
    {
        using var certificate = SelfSigned(notBefore: -400, notAfter: -2);

        var validate = () => Validate(IdToken(certificate, issuer: "https://attacker.example.com/"), certificate);

        validate.Should().Throw<SecurityTokenInvalidIssuerException>();
    }

    private static X509Certificate2 SelfSigned(int notBefore, int notAfter)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=idp-signing-test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        return request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(notBefore), DateTimeOffset.UtcNow.AddDays(notAfter));
    }

    private static string IdToken(
        X509Certificate2 certificate,
        string issuer = Issuer,
        string audience = ClientId,
        DateTime? expires = null) =>
        ExpiringIdToken(certificate, issuer, audience, expires ?? DateTime.UtcNow.AddMinutes(5));

    private static string ExpiringIdToken(
        X509Certificate2 certificate, string issuer, string audience, DateTime expiresAt) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            IssuedAt = expiresAt.AddMinutes(-10),
            NotBefore = expiresAt.AddMinutes(-10),
            Expires = expiresAt,
            SigningCredentials = new SigningCredentials(
                new X509SecurityKey(certificate), SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object> { ["sub"] = "subject-123" },
        });

    private static ClaimsPrincipal Validate(string idToken, X509Certificate2 publishedCertificate) =>
        new JwtSecurityTokenHandler().ValidateToken(
            idToken,
            OidcBackchannelClient.CreateIdTokenValidationParameters(
                Issuer, ClientId, [new X509SecurityKey(publishedCertificate)]),
            out _);
}
