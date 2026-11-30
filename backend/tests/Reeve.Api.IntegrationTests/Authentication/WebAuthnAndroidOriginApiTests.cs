using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Xunit;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class WebAuthnAndroidOriginApiTests : IDisposable
{
    private const string TestPassword = "PasskeyOrigin!88";

    private const string ConfiguredAndroidOrigin = "android:apk-key-hash:SsmtGSgeuOmQLZyQMNaSkW76j0dyifByYI9ab3eu_Pk";

    private const string ForeignAndroidOrigin = "android:apk-key-hash:TTTTGSgeuOmQLZyQMNaSkW76j0dyifByYI9ab3eu_Pk";

    private readonly ReeveApiFactory factory;

    private readonly List<WebApplicationFactory<Program>> derivedFactories = [];

    public WebAuthnAndroidOriginApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public void Dispose()
    {
        foreach (var derived in derivedFactories)
        {
            derived.Dispose();
        }
    }

    [Fact]
    public async Task An_assertion_from_an_unlisted_android_origin_returns_401_origin_not_allowed()
    {
        var arranged = await ArrangeAsync();

        var response = await arranged.Client.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/verify-assertion",
            new WebAuthnVerifyAssertionRequest(
                arranged.ChallengeToken,
                BuildAssertionJson(arranged.UserId, arranged.CredentialId, ForeignAndroidOrigin))
            {
                BindingVerifier = arranged.Verifier,
            });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Detail.Should().Be("origin_not_allowed",
            "the mobile client turns this exact string into the 'this app build is not registered' message; "
            + "a generic signature failure would send the user round the retry loop forever");
    }

    [Fact]
    public async Task An_assertion_from_the_configured_android_origin_is_not_refused_for_its_origin()
    {
        var arranged = await ArrangeAsync();

        var response = await arranged.Client.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/verify-assertion",
            new WebAuthnVerifyAssertionRequest(
                arranged.ChallengeToken,
                BuildAssertionJson(arranged.UserId, arranged.CredentialId, ConfiguredAndroidOrigin))
            {
                BindingVerifier = arranged.Verifier,
            });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Detail.Should().NotBe("origin_not_allowed");
    }

    [Fact]
    public async Task An_unbound_caller_is_refused_for_the_binding_before_its_origin_is_ever_judged()
    {
        var arranged = await ArrangeAsync();

        var response = await arranged.Client.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/verify-assertion",
            new WebAuthnVerifyAssertionRequest(
                arranged.ChallengeToken,
                BuildAssertionJson(arranged.UserId, arranged.CredentialId, ForeignAndroidOrigin))
            {
                BindingVerifier = NewVerifier(),
            });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem!.Detail.Should().Be("expired_challenge",
            "an unbound caller learns nothing about the origin allow-list");
    }

    private sealed record Arranged(
        HttpClient Client,
        Guid UserId,
        byte[] CredentialId,
        string ChallengeToken,
        string Verifier);

    private async Task<Arranged> ArrangeAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var androidFactory = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Authentication:WebAuthn:AllowedOrigins:2", ConfiguredAndroidOrigin));
        derivedFactories.Add(androidFactory);

        var userName = $"passkey-origin-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(userName, SeedIds.HouseholdMemberRoleId, TestPassword);

        var credentialId = RandomNumberGenerator.GetBytes(32);
        using (var scope = androidFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.UserWebAuthnCredentials.Add(UserWebAuthnCredential.Create(
                id: Guid.NewGuid(),
                userId: userId,
                credentialId: credentialId,
                publicKey: new byte[77],
                signCount: 0,
                aaGuid: null,
                transports: ["internal"],
                friendlyName: "Pixel",
                attestationFormat: "none",
                userVerified: true,
                createdAtUtc: DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        var client = androidFactory.CreateClient();
        var verifier = NewVerifier();

        var loginResponse = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, TestPassword) { BindingVerifier = verifier });
        loginResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        login!.Requires2Fa.Should().BeTrue("the seeded credential makes this account a 2FA account");

        var beginResponse = await client.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/begin-assertion",
            new WebAuthnBeginAssertionRequest(login.ChallengeToken!) { BindingVerifier = verifier });
        beginResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var begin = await beginResponse.Content.ReadFromJsonAsync<WebAuthnBeginAssertionResponse>();

        return new Arranged(client, userId, credentialId, begin!.ChallengeToken, verifier);
    }

    private static string NewVerifier() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string BuildAssertionJson(Guid userId, byte[] credentialId, string origin)
    {
        var clientData = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            type = "webauthn.get",
            challenge = "AAAAAAAAAAAAAAAAAAAAAA",
            origin,
            androidPackageName = "dev.reeve_iot.mobile",
        }));

        var response = new AuthenticatorAssertionRawResponse
        {
            Id = Convert.ToBase64String(credentialId).Replace('+', '-').Replace('/', '_').TrimEnd('='),
            RawId = credentialId,
            Type = PublicKeyCredentialType.PublicKey,
            Response = new AuthenticatorAssertionRawResponse.AssertionResponse
            {
                AuthenticatorData = new byte[37],
                Signature = new byte[64],
                ClientDataJson = clientData,
                UserHandle = userId.ToByteArray(),
            },
        };

        return JsonSerializer.Serialize(response);
    }
}
