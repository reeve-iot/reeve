using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OtpNet;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class OidcSkipTwoFactorApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public OidcSkipTwoFactorApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
    }

    [Fact]
    public async Task SkipTwoFactor_round_trips_through_the_integrations_api()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        using var client = factory.CreateClient();
        var adminId = await factory.CreateUserAsync(
            $"skip2fa-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var request = new UpdateOidcSettingsRequest(
            Enabled: true,
            DisableLocalLogin: false,
            Providers: new[]
            {
                new OidcProviderConfigurationRequest(
                    Id: Guid.NewGuid(),
                    Name: "Authentik",
                    Issuer: "https://auth.example.com/application/o/reeve/",
                    MetadataAddress: "https://auth.example.com/application/o/reeve/.well-known/openid-configuration",
                    AuthorizationEndpoint: "https://auth.example.com/application/o/authorize/",
                    TokenEndpoint: "https://auth.example.com/application/o/token/",
                    ClientId: "reeve-client",
                    ClientSecret: "super-secret",
                    Scope: "openid profile email",
                    CallbackPath: "/api/auth/oidc/callback",
                    AutoProvisionUsers: false,
                    UseIdpRoles: false,
                    RolesClaimName: null)
                {
                    SkipTwoFactor = true
                }
            });

        var putResponse = await client.PutAsJsonAsync("/api/integrations/oidc", request);
        putResponse.EnsureSuccessStatusCode();

        var settings = await client.GetFromJsonAsync<IntegrationsResponse>("/api/integrations");
        settings.Should().NotBeNull();
        settings!.Oidc.Providers.Should().ContainSingle()
            .Which.SkipTwoFactor.Should().BeTrue(
                "a provider saved with SkipTwoFactor=true must read back as true — the settings store must " +
                "carry the flag through both the persisted record and the response mapping");
    }

    [Fact]
    public async Task SkipTwoFactor_defaults_to_off_when_the_request_omits_it()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        using var client = factory.CreateClient();
        var adminId = await factory.CreateUserAsync(
            $"skip2fa-default-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var putResponse = await client.PutAsJsonAsync(
            "/api/integrations/oidc",
            new UpdateOidcSettingsRequest(
                Enabled: true,
                DisableLocalLogin: false,
                Providers: new[]
                {
                    new OidcProviderConfigurationRequest(
                        Id: Guid.NewGuid(),
                        Name: "Authentik",
                        Issuer: "https://auth.example.com/application/o/reeve/",
                        MetadataAddress: "https://auth.example.com/application/o/reeve/.well-known/openid-configuration",
                        AuthorizationEndpoint: "https://auth.example.com/application/o/authorize/",
                        TokenEndpoint: "https://auth.example.com/application/o/token/",
                        ClientId: "reeve-client",
                        ClientSecret: "super-secret",
                        Scope: "openid profile email",
                        CallbackPath: "/api/auth/oidc/callback",
                        AutoProvisionUsers: false,
                        UseIdpRoles: false,
                        RolesClaimName: null)
                }));
        putResponse.EnsureSuccessStatusCode();

        var settings = await client.GetFromJsonAsync<IntegrationsResponse>("/api/integrations");
        settings!.Oidc.Providers.Should().ContainSingle()
            .Which.SkipTwoFactor.Should().BeFalse(
                "omitting the flag must leave second-factor enforcement ON — the safe value is the default");
    }

    [Fact]
    public async Task Settings_json_written_before_the_flag_existed_loads_as_off()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        using var client = factory.CreateClient();
        var adminId = await factory.CreateUserAsync(
            $"skip2fa-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        const string FlaglessJson = """
            {
              "enabled": true,
              "disableLocalLogin": false,
              "providers": [
                {
                  "id": "8f1b9c2a-4d7e-4a1f-9c33-0b6d5e2a7c11",
                  "name": "no-flag",
                  "issuer": "https://auth.example.com/application/o/reeve/",
                  "metadataAddress": "https://auth.example.com/application/o/reeve/.well-known/openid-configuration",
                  "authorizationEndpoint": "https://auth.example.com/application/o/authorize/",
                  "tokenEndpoint": "https://auth.example.com/application/o/token/",
                  "clientId": "reeve-client",
                  "clientSecret": null,
                  "scope": "openid profile email",
                  "callbackPath": "/api/auth/oidc/callback",
                  "autoProvisionUsers": false,
                  "useIdpRoles": false,
                  "rolesClaimName": null,
                  "trustEmailForLinking": true
                },
                {
                  "id": "3c4d5e6f-7a8b-4c9d-8e1f-2a3b4c5d6e7f",
                  "name": "with-flag",
                  "issuer": "https://auth2.example.com/application/o/reeve/",
                  "metadataAddress": "https://auth2.example.com/application/o/reeve/.well-known/openid-configuration",
                  "authorizationEndpoint": "https://auth2.example.com/application/o/authorize/",
                  "tokenEndpoint": "https://auth2.example.com/application/o/token/",
                  "clientId": "reeve-client-2",
                  "clientSecret": null,
                  "scope": "openid profile email",
                  "callbackPath": "/api/auth/oidc/callback",
                  "autoProvisionUsers": false,
                  "useIdpRoles": false,
                  "rolesClaimName": null,
                  "trustEmailForLinking": false,
                  "skipTwoFactor": true
                }
              ]
            }
            """;

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
            dbContext.IntegrationSettings.Add(new IntegrationSetting(
                Guid.NewGuid(),
                "oidc",
                "settings",
                FlaglessJson,
                clock.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        var settings = await client.GetFromJsonAsync<IntegrationsResponse>("/api/integrations");
        settings.Should().NotBeNull();

        var withoutFlag = settings!.Oidc.Providers.Single(p => p.Name == "no-flag");
        withoutFlag.SkipTwoFactor.Should().BeFalse(
            "settings JSON without the flag must deserialize to the safe value — an appended " +
            "positional parameter with a default is what makes that true");
        withoutFlag.TrustEmailForLinking.Should().BeTrue(
            "the neighbouring flag must survive the same deserialization, proving the payload really was read");

        var withFlag = settings.Oidc.Providers.Single(p => p.Name == "with-flag");
        withFlag.SkipTwoFactor.Should().BeTrue(
            "a stored payload that DOES carry skipTwoFactor must survive the round trip through " +
            "StoredOidcProvider and MapProvider — this is the half of the fact that can go red, " +
            "because a dropped key and an absent key both read back as false");
    }

    [Fact]
    public async Task SkipTwoFactor_skips_the_oidc_challenge_but_local_password_login_still_demands_it()
    {
        const string LocalPassword = "SkipTwoFactorTestPass!123";
        var oidcSubject = $"oidc-subject-skip-{Guid.NewGuid():N}";
        var issuer = "https://auth.example.com/application/o/reeve/";
        var stubBackchannel = new StubOidcBackchannel(new OidcAuthenticatedUser(
            Subject: oidcSubject,
            Email: $"oidc-skip-{Guid.NewGuid():N}@example.com",
            EmailVerified: true,
            DisplayName: "OIDC Skip User",
            UserName: null,
            ProviderName: "Authentik",
            IdpRoles: Array.Empty<string>()));

        using var oidcFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IOidcBackchannelClient>();
                services.AddSingleton<IOidcBackchannelClient>(stubBackchannel);
            });
        });

        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        using var client = oidcFactory.CreateClient();

        var adminId = await factory.CreateUserAsync(
            $"skip2fa-gate-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var putResponse = await client.PutAsJsonAsync(
            "/api/integrations/oidc",
            new UpdateOidcSettingsRequest(
                Enabled: true,
                DisableLocalLogin: false,
                Providers: new[]
                {
                    new OidcProviderConfigurationRequest(
                        Id: Guid.NewGuid(),
                        Name: "Authentik",
                        Issuer: issuer,
                        MetadataAddress: $"{issuer}.well-known/openid-configuration",
                        AuthorizationEndpoint: "https://auth.example.com/application/o/authorize/",
                        TokenEndpoint: "https://auth.example.com/application/o/token/",
                        ClientId: "reeve-client",
                        ClientSecret: "super-secret",
                        Scope: "openid profile email",
                        CallbackPath: "/api/auth/oidc/callback",
                        AutoProvisionUsers: false,
                        UseIdpRoles: false,
                        RolesClaimName: null)
                    {
                        SkipTwoFactor = true
                    }
                }));
        putResponse.EnsureSuccessStatusCode();

        var providers = await client.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>(
            "/api/auth/oidc/providers");
        var providerId = providers!.Single(p => p.Name == "Authentik").Id;

        var userName = $"skip2fa-user-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            userName, SeedIds.HouseholdMemberRoleId, LocalPassword);

        using (var scope = oidcFactory.Services.CreateScope())
        {
            var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();
            var enrollment = await totpService.BeginEnrollmentAsync(userId, cancellationToken: CancellationToken.None);
            var code = new Totp(Base32Encoding.ToBytes(enrollment.Secret), step: 30, OtpHashMode.Sha1, totpSize: 6)
                .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
            await totpService.ConfirmEnrollmentAsync(userId, code, cancellationToken: CancellationToken.None);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
            dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(
                Guid.NewGuid(), userId, issuer, oidcSubject, "Authentik", clock.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        TestAuthHandler.UserId = userId;

        var bindingVerifier = NewVerifier();

        var challengeResponse = await client.PostAsJsonAsync(
            "/api/auth/oidc/challenge",
            new OidcChallengeRequest(providerId) { BindingVerifier = bindingVerifier });
        challengeResponse.EnsureSuccessStatusCode();
        var challengePayload = await challengeResponse.Content.ReadFromJsonAsync<OidcChallengeClientResponse>();
        var state = ExtractQueryParameter(challengePayload!.AuthorizationUrl, "state");

        var callbackResponse = await client.GetAsync(
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state!)}");
        callbackResponse.EnsureSuccessStatusCode();
        var callbackBody = await callbackResponse.Content.ReadAsStringAsync();

        var challengedShape = JsonSerializer.Deserialize<LoginClientResponse>(callbackBody, WebJson);
        challengedShape!.Requires2Fa.Should().BeFalse(
            "SkipTwoFactor is on for this provider, so the OIDC callback must not take the " +
            "challenge exit at all — that exit is the only one that sets requires2Fa");
        challengedShape.ChallengeToken.Should().BeNull(
            "no challenge exit means no challenge token on the wire");

        var callbackPayload = JsonSerializer.Deserialize<OidcCallbackResponse>(callbackBody, WebJson);
        callbackPayload!.TotpChallengeToken.Should().BeNull(
            "SkipTwoFactor is on for this provider, so the OIDC callback must not mint a challenge");
        callbackPayload.User.Should().NotBeNull(
            "the completed exit embeds the signed-in user — its absence would mean the challenge " +
            "exit was taken and the two assertions above passed only because their keys were absent");
        callbackPayload.User.Id.Should().Be(userId);
        callbackResponse.Headers.GetValues("Set-Cookie")
            .Should().Contain(c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
                "the OIDC callback must issue the session directly when the challenge is skipped");

        var loginResponse = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, LocalPassword) { BindingVerifier = NewVerifier() });
        loginResponse.EnsureSuccessStatusCode();
        var loginPayload = await loginResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        loginPayload!.Requires2Fa.Should().BeTrue(
            "SkipTwoFactor is scoped to the OIDC callback — a local password login by the same user " +
            "must still be challenged, or the flag has widened into an account-wide 2FA bypass");
        loginPayload.User.Should().BeNull(
            "the local login must not issue a session before the second factor is verified");
    }

    [Fact]
    public async Task SkipTwoFactor_also_skips_a_passkey_only_account()
    {
        var oidcSubject = $"oidc-subject-passkey-{Guid.NewGuid():N}";
        var issuer = "https://auth.example.com/application/o/reeve/";
        var stubBackchannel = new StubOidcBackchannel(new OidcAuthenticatedUser(
            Subject: oidcSubject,
            Email: $"oidc-passkey-{Guid.NewGuid():N}@example.com",
            EmailVerified: true,
            DisplayName: "OIDC Passkey User",
            UserName: null,
            ProviderName: "Authentik",
            IdpRoles: Array.Empty<string>()));

        using var oidcFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IOidcBackchannelClient>();
                services.AddSingleton<IOidcBackchannelClient>(stubBackchannel);
            });
        });

        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        using var client = oidcFactory.CreateClient();

        var adminId = await factory.CreateUserAsync(
            $"skip2fa-passkey-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var putResponse = await client.PutAsJsonAsync(
            "/api/integrations/oidc",
            new UpdateOidcSettingsRequest(
                Enabled: true,
                DisableLocalLogin: false,
                Providers: new[]
                {
                    new OidcProviderConfigurationRequest(
                        Id: Guid.NewGuid(),
                        Name: "Authentik",
                        Issuer: issuer,
                        MetadataAddress: $"{issuer}.well-known/openid-configuration",
                        AuthorizationEndpoint: "https://auth.example.com/application/o/authorize/",
                        TokenEndpoint: "https://auth.example.com/application/o/token/",
                        ClientId: "reeve-client",
                        ClientSecret: "super-secret",
                        Scope: "openid profile email",
                        CallbackPath: "/api/auth/oidc/callback",
                        AutoProvisionUsers: false,
                        UseIdpRoles: false,
                        RolesClaimName: null)
                    {
                        SkipTwoFactor = true
                    }
                }));
        putResponse.EnsureSuccessStatusCode();

        var providers = await client.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>(
            "/api/auth/oidc/providers");
        var providerId = providers!.Single(p => p.Name == "Authentik").Id;

        var userId = await factory.CreateUserAsync(
            $"skip2fa-passkey-user-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();

            var credentialId = new byte[64];
            var publicKey = new byte[77];
            Random.Shared.NextBytes(credentialId);
            Random.Shared.NextBytes(publicKey);
            dbContext.UserWebAuthnCredentials.Add(UserWebAuthnCredential.Create(
                id: Guid.NewGuid(),
                userId: userId,
                credentialId: credentialId,
                publicKey: publicKey,
                signCount: 0,
                aaGuid: Guid.NewGuid(),
                transports: new[] { "internal" },
                friendlyName: "Passkey",
                attestationFormat: "none",
                userVerified: true,
                createdAtUtc: clock.UtcNow));

            dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(
                Guid.NewGuid(), userId, issuer, oidcSubject, "Authentik", clock.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        TestAuthHandler.UserId = userId;

        var challengeResponse = await client.PostAsJsonAsync(
            "/api/auth/oidc/challenge",
            new OidcChallengeRequest(providerId) { BindingVerifier = NewVerifier() });
        challengeResponse.EnsureSuccessStatusCode();
        var challengePayload = await challengeResponse.Content.ReadFromJsonAsync<OidcChallengeClientResponse>();
        var state = ExtractQueryParameter(challengePayload!.AuthorizationUrl, "state");

        var callbackResponse = await client.GetAsync(
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state!)}");
        callbackResponse.EnsureSuccessStatusCode();
        var callbackBody = await callbackResponse.Content.ReadAsStringAsync();

        var challengedShape = JsonSerializer.Deserialize<LoginClientResponse>(callbackBody, WebJson);
        challengedShape!.Requires2Fa.Should().BeFalse(
            "SkipTwoFactor covers the ONE gate, which asks about passkeys as well as authenticator " +
            "codes — a gate that skips only TOTP would still challenge this user");

        var callbackPayload = JsonSerializer.Deserialize<OidcCallbackResponse>(callbackBody, WebJson);
        callbackPayload!.TotpChallengeToken.Should().BeNull(
            "SkipTwoFactor covers the ONE gate, which asks about passkeys as well as authenticator " +
            "codes — a gate that skips only TOTP would still challenge this user");
        callbackPayload.AvailableMethods.Should().BeNull(
            "no methods are offered when no challenge was minted");
        callbackPayload.User.Should().NotBeNull(
            "the completed exit embeds the signed-in user — the positive half of this fact");
        callbackPayload.User.Id.Should().Be(userId);
        callbackResponse.Headers.GetValues("Set-Cookie")
            .Should().Contain(c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
                "the session is issued directly, exactly as for the TOTP-enrolled user");
    }

    [Fact]
    public async Task Enabling_SkipTwoFactor_writes_an_audit_entry_naming_the_provider()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        using var client = factory.CreateClient();
        var adminId = await factory.CreateUserAsync(
            $"skip2fa-audit-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var providerId = Guid.NewGuid();

        UpdateOidcSettingsRequest Build(bool skipTwoFactor) => new(
            Enabled: true,
            DisableLocalLogin: false,
            Providers: new[]
            {
                new OidcProviderConfigurationRequest(
                    Id: providerId,
                    Name: "Authentik",
                    Issuer: "https://auth.example.com/application/o/reeve/",
                    MetadataAddress: "https://auth.example.com/application/o/reeve/.well-known/openid-configuration",
                    AuthorizationEndpoint: "https://auth.example.com/application/o/authorize/",
                    TokenEndpoint: "https://auth.example.com/application/o/token/",
                    ClientId: "reeve-client",
                    ClientSecret: "super-secret",
                    Scope: "openid profile email",
                    CallbackPath: "/api/auth/oidc/callback",
                    AutoProvisionUsers: false,
                    UseIdpRoles: false,
                    RolesClaimName: null)
                {
                    SkipTwoFactor = skipTwoFactor
                }
            });

        (await client.PutAsJsonAsync("/api/integrations/oidc", Build(skipTwoFactor: false))).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync("/api/integrations/oidc", Build(skipTwoFactor: true))).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync("/api/integrations/oidc", Build(skipTwoFactor: true))).EnsureSuccessStatusCode();

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entries = await dbContext.AuditEntries
            .Where(entry => entry.EventType == "integrations.oidc.skip_two_factor_enabled")
            .ToListAsync();

        entries.Should().ContainSingle(
            "the entry is written on the OFF→ON transition only: the first save had the flag off and the " +
            "third was a no-op re-save");
        entries[0].UserId.Should().Be(adminId, "the audit row must name the operator who made the change");
        entries[0].MetadataJson.Should().Contain("Authentik",
            "the row must name the provider — a provider COUNT cannot answer which issuer was weakened");
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static string NewVerifier() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string? ExtractQueryParameter(string url, string parameterName)
    {
        var queryStart = url.IndexOf('?');
        if (queryStart < 0)
        {
            return null;
        }

        foreach (var pair in url[(queryStart + 1)..].Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0 && string.Equals(pair[..eq], parameterName, StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return null;
    }

    private sealed class StubOidcBackchannel(OidcAuthenticatedUser user) : IOidcBackchannelClient
    {
        public Task<OidcExchangeResult> ExchangeCodeForUserAsync(OidcBackchannelRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OidcExchangeResult(user, "stub-refresh-token", DateTimeOffset.UtcNow.AddHours(1)));

        public Task<OidcRefreshAnswer> RefreshTokensAsync(OidcRefreshRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OidcRefreshAnswer("stub-id-token", "stub-refresh-token", 3600));

        public Task<OidcExchangeResult> ValidateRefreshAsync(OidcRefreshRequest request, OidcRefreshAnswer answer, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OidcExchangeResult(user, answer.RefreshToken, DateTimeOffset.UtcNow.AddHours(1)));
    }
}
