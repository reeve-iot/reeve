using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OtpNet;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class OidcTwoFactorApiTests
{
    private readonly ReeveApiFactory factory;

    private const string TestPassword = "OidcTotpTestPass!123";

    public OidcTwoFactorApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public async Task OidcCallback_with_confirmed_totp_returns_2fa_required_and_no_session_cookie()
    {
        var oidcSubject = $"oidc-subject-totp-{Guid.NewGuid():N}";
        var oidcEmail = $"oidc-totp-{Guid.NewGuid():N}@example.com";
        var stubBackchannel = new StubOidcBackchannelClient(new OidcAuthenticatedUser(
            Subject: oidcSubject,
            Email: oidcEmail,
            EmailVerified: true,
            DisplayName: "OIDC Totp User",
            UserName: null,
            ProviderName: "Authentik",
            IdpRoles: Array.Empty<string>()));

        using var oidcFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(IOidcBackchannelClient));
                services.AddSingleton<IOidcBackchannelClient>(stubBackchannel);
            });
        });

        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        using var client = oidcFactory.CreateClient();

        var adminId = await factory.CreateUserAsync(
            $"oidc-totp-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var updateOidcResponse = await client.PutAsJsonAsync(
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
        updateOidcResponse.EnsureSuccessStatusCode();

        var providersResponse = await client.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>(
            "/api/auth/oidc/providers");
        providersResponse.Should().NotBeNull();
        var configuredProvider = providersResponse!.SingleOrDefault(p => p.Name == "Authentik");
        configuredProvider.Should().NotBeNull("the OIDC provider should have been persisted");
        var configuredProviderId = configuredProvider!.Id;

        var (linkedUserId, _, secret) = await CreateUserWithConfirmedTotpAsync(
            services: oidcFactory.Services,
            userName: $"oidc-totp-user-{Guid.NewGuid():N}",
            roleId: SeedIds.HouseholdMemberRoleId,
            password: TestPassword);

        await CreateExternalIdentityLinkAsync(
            userId: linkedUserId,
            issuer: "https://auth.example.com/application/o/reeve/",
            subject: oidcSubject,
            providerName: "Authentik");

        TestAuthHandler.UserId = linkedUserId;

        var bindingVerifier = NewVerifier();

        var challengeResponse = await client.PostAsJsonAsync(
            "/api/auth/oidc/challenge",
            new OidcChallengeRequest(configuredProviderId) { BindingVerifier = bindingVerifier });
        challengeResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "the OIDC challenge endpoint must accept a valid provider id");
        var challengePayload = await challengeResponse.Content.ReadFromJsonAsync<OidcChallengeClientResponse>();
        challengePayload.Should().NotBeNull();

        challengeResponse.Headers.GetValues("Set-Cookie")
            .Should().Contain(c => c.StartsWith("oidc_state=", StringComparison.Ordinal),
                "oidc_state cookie must be set so the callback can validate it");
        challengeResponse.Headers.GetValues("Set-Cookie")
            .Should().Contain(c => c.StartsWith("oidc_pkce=", StringComparison.Ordinal),
                "oidc_pkce cookie must be set so the callback can validate it");

        var stateValue = ExtractQueryParameter(challengePayload!.AuthorizationUrl, "state");
        stateValue.Should().NotBeNullOrWhiteSpace();

        var callbackResponse = await client.GetAsync(
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(stateValue!)}");

        callbackResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "the OIDC callback must succeed for a user with a confirmed TOTP enrollment");

        var callbackPayload = await callbackResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        callbackPayload.Should().NotBeNull();
        callbackPayload!.Requires2Fa.Should().BeTrue(
            "user with a confirmed TOTP enrollment must be challenged for 2FA on OIDC sign-in");
        callbackPayload.ChallengeToken.Should().NotBeNullOrWhiteSpace(
            "the OIDC + 2FA branch must mint an opaque challenge token, same shape as the password branch");
        callbackPayload.RequiresPasswordChange.Should().BeFalse(
            "RequiresPasswordChange is only meaningful for the password / bootstrap path");
        callbackPayload.User.Should().BeNull(
            "no session must be issued until the 2FA challenge is verified");

        var setCookies = callbackResponse.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.ToArray()
            : Array.Empty<string>();
        setCookies.Should().NotContain(
            c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            $"{SessionCookieDefaults.CookieName} session cookie must NOT be issued until 2FA is verified");

        var totpCode = ComputeTotp(secret);
        var verifyResponse = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(callbackPayload.ChallengeToken!, totpCode) { BindingVerifier = bindingVerifier });

        verifyResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "valid TOTP on the OIDC-issued challenge token must complete the sign-in (parity with password branch)");
        var verifyPayload = await verifyResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        verifyPayload.Should().NotBeNull();
        verifyPayload!.User.Should().NotBeNull(
            "session must be issued after successful 2FA verify on the OIDC branch");
        verifyPayload.User!.Id.Should().Be(linkedUserId,
            "the issued session must belong to the OIDC-linked user, not a different/auto-provisioned identity");

        verifyResponse.Headers.Should().ContainKey("Set-Cookie",
            "rv_session cookie must finally be set on the verify response");
    }

    [Fact]
    public async Task OidcCallback_without_totp_enrollment_completes_without_challenge_and_issues_session()
    {
        var oidcSubject = $"oidc-subject-no-totp-{Guid.NewGuid():N}";
        var stubBackchannel = new StubOidcBackchannelClient(new OidcAuthenticatedUser(
            Subject: oidcSubject,
            Email: $"oidc-no-totp-{Guid.NewGuid():N}@example.com",
            EmailVerified: true,
            DisplayName: "OIDC No-Totp User",
            UserName: null,
            ProviderName: "Authentik",
            IdpRoles: Array.Empty<string>()));

        using var oidcFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(IOidcBackchannelClient));
                services.AddSingleton<IOidcBackchannelClient>(stubBackchannel);
            });
        });

        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        using var client = oidcFactory.CreateClient();

        var adminId = await factory.CreateUserAsync(
            $"oidc-notfa-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var updateOidcResponse = await client.PutAsJsonAsync(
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
        updateOidcResponse.EnsureSuccessStatusCode();

        var providersResponse = await client.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>(
            "/api/auth/oidc/providers");
        providersResponse.Should().NotBeNull();
        var configuredProviderId = providersResponse!.Single(p => p.Name == "Authentik").Id;

        var linkedUserId = await factory.CreateUserAsync(
            $"oidc-notfa-user-{Guid.NewGuid():N}",
            SeedIds.HouseholdMemberRoleId);

        await CreateExternalIdentityLinkAsync(
            userId: linkedUserId,
            issuer: "https://auth.example.com/application/o/reeve/",
            subject: oidcSubject,
            providerName: "Authentik");

        TestAuthHandler.UserId = linkedUserId;

        var challengeResponse = await client.PostAsJsonAsync(
            "/api/auth/oidc/challenge",
            new OidcChallengeRequest(configuredProviderId));
        challengeResponse.EnsureSuccessStatusCode();
        var challengePayload = await challengeResponse.Content.ReadFromJsonAsync<OidcChallengeClientResponse>();
        challengePayload.Should().NotBeNull();
        var stateValue = ExtractQueryParameter(challengePayload!.AuthorizationUrl, "state");

        var callbackResponse = await client.GetAsync(
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(stateValue!)}");

        callbackResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "the OIDC callback must succeed for a user without TOTP enrollment");

        var callbackPayload = await callbackResponse.Content.ReadFromJsonAsync<OidcCallbackResponse>();
        callbackPayload.Should().NotBeNull();
        callbackPayload!.TotpChallengeToken.Should().BeNull(
            "a user without a confirmed TOTP enrollment must NOT receive a TOTP challenge token");
        callbackPayload.User.Should().NotBeNull(
            "the issued response must contain the authenticated user");
        callbackPayload.User.Id.Should().Be(linkedUserId);

        var setCookies = callbackResponse.Headers.GetValues("Set-Cookie").ToArray();
        setCookies.Should().Contain(
            c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            $"{SessionCookieDefaults.CookieName} session cookie MUST be issued when no 2FA is required (control-pair)");
    }

    [Fact]
    public async Task OidcCallback_html_handoff_carries_the_challenge_token_and_the_enrolled_methods()
    {
        var oidcSubject = $"oidc-subject-handoff-{Guid.NewGuid():N}";
        var stubBackchannel = new StubOidcBackchannelClient(new OidcAuthenticatedUser(
            Subject: oidcSubject,
            Email: $"oidc-handoff-{Guid.NewGuid():N}@example.com",
            EmailVerified: true,
            DisplayName: "OIDC Handoff User",
            UserName: null,
            ProviderName: "Authentik",
            IdpRoles: Array.Empty<string>()));

        using var oidcFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(IOidcBackchannelClient));
                services.AddSingleton<IOidcBackchannelClient>(stubBackchannel);
            });
        });

        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        using var client = oidcFactory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var adminId = await factory.CreateUserAsync(
            $"oidc-handoff-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var updateOidcResponse = await client.PutAsJsonAsync(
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
        updateOidcResponse.EnsureSuccessStatusCode();

        var providersResponse = await client.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>(
            "/api/auth/oidc/providers");
        providersResponse.Should().NotBeNull();
        var configuredProviderId = providersResponse!.Single(p => p.Name == "Authentik").Id;

        var (linkedUserId, _, _) = await CreateUserWithConfirmedTotpAsync(
            services: oidcFactory.Services,
            userName: $"oidc-handoff-user-{Guid.NewGuid():N}",
            roleId: SeedIds.HouseholdMemberRoleId,
            password: TestPassword);

        await CreateExternalIdentityLinkAsync(
            userId: linkedUserId,
            issuer: "https://auth.example.com/application/o/reeve/",
            subject: oidcSubject,
            providerName: "Authentik");

        TestAuthHandler.UserId = linkedUserId;

        var challengeResponse = await client.PostAsJsonAsync(
            "/api/auth/oidc/challenge",
            new OidcChallengeRequest(configuredProviderId) { BindingVerifier = NewVerifier() });
        challengeResponse.EnsureSuccessStatusCode();
        var challengePayload = await challengeResponse.Content.ReadFromJsonAsync<OidcChallengeClientResponse>();
        challengePayload.Should().NotBeNull();
        var stateValue = ExtractQueryParameter(challengePayload!.AuthorizationUrl, "state");
        stateValue.Should().NotBeNullOrWhiteSpace();

        using var callbackRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(stateValue!)}");
        callbackRequest.Headers.Add("Accept", "text/html");
        var callbackResponse = await client.SendAsync(callbackRequest);

        callbackResponse.StatusCode.Should().Be(HttpStatusCode.Found,
            "a browser navigation must be redirected to the SPA, not answered with JSON");

        var location = callbackResponse.Headers.Location.Should().NotBeNull().And.Subject!.ToString();

        var redirect = new Uri(location, UriKind.Absolute);
        redirect.AbsolutePath.Should().Be("/login", "the SPA login screen is where the handoff is redeemed");

        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(redirect.Query);
        query.Should().ContainKey("challengeToken");
        query["challengeToken"].ToString().Should().NotBeNullOrWhiteSpace();
        query["challengeToken"].Should().HaveCount(1);

        query.Should().ContainKey("method");
        query["method"].ToArray().Should().Equal("totp", "backup_code");

        query.Keys.Should().BeEquivalentTo(new[] { "challengeToken", "method" });

        var setCookies = callbackResponse.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.ToArray()
            : Array.Empty<string>();
        setCookies.Should().NotContain(
            c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            $"{SessionCookieDefaults.CookieName} must NOT be issued on the handoff branch either");
    }

    [Fact]
    public async Task OidcCallback_binds_the_challenge_to_the_verifier_the_SPA_committed_at_start()
    {
        using var arrangement = await ArrangeLinkedTotpUserAsync("bind-json");
        var verifier = NewVerifier();

        var challengeResponse = await arrangement.Client.PostAsJsonAsync(
            "/api/auth/oidc/challenge",
            new OidcChallengeRequest(arrangement.ProviderId) { BindingVerifier = verifier });
        challengeResponse.EnsureSuccessStatusCode();
        var state = ExtractQueryParameter(
            (await challengeResponse.Content.ReadFromJsonAsync<OidcChallengeClientResponse>())!.AuthorizationUrl,
            "state");

        var callback = await arrangement.Client.GetAsync(
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state!)}");
        callback.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await callback.Content.ReadFromJsonAsync<LoginClientResponse>();
        body!.Requires2Fa.Should().BeTrue();
        body.ChallengeToken.Should().NotBeNullOrWhiteSpace();

        var ok = await arrangement.Client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(body.ChallengeToken!, ComputeTotp(arrangement.Secret))
            {
                BindingVerifier = verifier
            });
        ok.StatusCode.Should().Be(HttpStatusCode.OK,
            "the commitment sealed into the signed oidc_pkce payload must reach the mint at the callback");
    }

    [Fact]
    public async Task OidcCallback_html_handoff_mints_a_challenge_redeemable_with_the_same_verifier()
    {
        using var arrangement = await ArrangeLinkedTotpUserAsync("bind-html", allowAutoRedirect: false);
        var verifier = NewVerifier();

        var challengeResponse = await arrangement.Client.PostAsJsonAsync(
            "/api/auth/oidc/challenge",
            new OidcChallengeRequest(arrangement.ProviderId) { BindingVerifier = verifier });
        challengeResponse.EnsureSuccessStatusCode();
        var state = ExtractQueryParameter(
            (await challengeResponse.Content.ReadFromJsonAsync<OidcChallengeClientResponse>())!.AuthorizationUrl,
            "state");

        using var callbackRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state!)}");
        callbackRequest.Headers.Add("Accept", "text/html");
        var callback = await arrangement.Client.SendAsync(callbackRequest);

        callback.StatusCode.Should().Be(HttpStatusCode.Found,
            "a browser navigation must be redirected to the SPA, not answered with JSON");
        var location = callback.Headers.Location.Should().NotBeNull().And.Subject!.ToString();
        var handoffToken = ExtractQueryParameter(location!, "challengeToken");
        handoffToken.Should().NotBeNullOrWhiteSpace();

        var ok = await arrangement.Client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(handoffToken!, ComputeTotp(arrangement.Secret))
            {
                BindingVerifier = verifier
            });
        ok.StatusCode.Should().Be(HttpStatusCode.OK,
            "the 302 handoff token must carry the same binding as the JSON one — one mint, two exits");
    }

    [Fact]
    public async Task OidcCallback_refuses_to_mint_a_challenge_when_the_signed_pkce_carries_no_commitment()
    {
        using var arrangement = await ArrangeLinkedTotpUserAsync("bind-missing");

        var challengeResponse = await arrangement.Client.PostAsJsonAsync(
            "/api/auth/oidc/challenge",
            new OidcChallengeRequest(arrangement.ProviderId));
        challengeResponse.EnsureSuccessStatusCode();
        var state = ExtractQueryParameter(
            (await challengeResponse.Content.ReadFromJsonAsync<OidcChallengeClientResponse>())!.AuthorizationUrl,
            "state");

        var callback = await arrangement.Client.GetAsync(
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state!)}");

        callback.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await callback.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>();
        problem!.Detail.Should().Be("binding_verifier_required");
    }

    private static string NewVerifier() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private async Task<LinkedTotpArrangement> ArrangeLinkedTotpUserAsync(string tag, bool allowAutoRedirect = true)
    {
        var oidcSubject = $"oidc-subject-{tag}-{Guid.NewGuid():N}";
        var stubBackchannel = new StubOidcBackchannelClient(new OidcAuthenticatedUser(
            Subject: oidcSubject,
            Email: $"oidc-{tag}-{Guid.NewGuid():N}@example.com",
            EmailVerified: true,
            DisplayName: $"OIDC {tag} User",
            UserName: null,
            ProviderName: "Authentik",
            IdpRoles: Array.Empty<string>()));

        var oidcFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(IOidcBackchannelClient));
                services.AddSingleton<IOidcBackchannelClient>(stubBackchannel);
            });
        });

        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var client = oidcFactory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = allowAutoRedirect,
        });

        var adminId = await factory.CreateUserAsync(
            $"oidc-{tag}-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var updateOidcResponse = await client.PutAsJsonAsync(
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
        updateOidcResponse.EnsureSuccessStatusCode();

        var providersResponse = await client.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>(
            "/api/auth/oidc/providers");
        providersResponse.Should().NotBeNull();
        var configuredProviderId = providersResponse!.Single(p => p.Name == "Authentik").Id;

        var (linkedUserId, _, secret) = await CreateUserWithConfirmedTotpAsync(
            services: oidcFactory.Services,
            userName: $"oidc-{tag}-user-{Guid.NewGuid():N}",
            roleId: SeedIds.HouseholdMemberRoleId,
            password: TestPassword);

        await CreateExternalIdentityLinkAsync(
            userId: linkedUserId,
            issuer: "https://auth.example.com/application/o/reeve/",
            subject: oidcSubject,
            providerName: "Authentik");

        TestAuthHandler.UserId = linkedUserId;

        return new LinkedTotpArrangement(oidcFactory, client, configuredProviderId, linkedUserId, secret);
    }

    private sealed class LinkedTotpArrangement : IDisposable
    {
        private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> oidcFactory;

        public LinkedTotpArrangement(
            Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> oidcFactory,
            HttpClient client,
            Guid providerId,
            Guid userId,
            string secret)
        {
            this.oidcFactory = oidcFactory;
            Client = client;
            ProviderId = providerId;
            UserId = userId;
            Secret = secret;
        }

        public HttpClient Client { get; }

        public Guid ProviderId { get; }

        public Guid UserId { get; }

        public string Secret { get; }

        public void Dispose()
        {
            Client.Dispose();
            oidcFactory.Dispose();
        }
    }

    private async Task<(Guid UserId, string UserName, string Secret)> CreateUserWithConfirmedTotpAsync(
        IServiceProvider services,
        string userName,
        Guid roleId,
        string password)
    {
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(userName, roleId, password);

        using var scope = services.CreateScope();
        var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();

        var enrollment = await totpService.BeginEnrollmentAsync(userId, CancellationToken.None);
        var secretBytes = Base32Encoding.ToBytes(enrollment.Secret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
        await totpService.ConfirmEnrollmentAsync(userId, code, cancellationToken: CancellationToken.None);

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var persisted = await dbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == userId);
        persisted.RecordUsedStep(1L, DateTimeOffset.UtcNow.AddYears(-1));
        await dbContext.SaveChangesAsync();

        return (userId, userName, enrollment.Secret);
    }

    private async Task CreateExternalIdentityLinkAsync(Guid userId, string issuer, string subject, string providerName)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
        dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(
            Guid.NewGuid(),
            userId,
            issuer,
            subject,
            providerName,
            clock.UtcNow));
        await dbContext.SaveChangesAsync();
    }

    private string ComputeTotp(string base32Secret)
    {
        var secretBytes = Base32Encoding.ToBytes(base32Secret);
        return new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
    }

    private static string? ExtractQueryParameter(string url, string parameterName)
    {
        var queryStart = url.IndexOf('?');
        if (queryStart < 0)
        {
            return null;
        }

        var query = url[(queryStart + 1)..];
        foreach (var pair in query.Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0)
            {
                continue;
            }

            var name = pair[..eq];
            if (string.Equals(name, parameterName, StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return null;
    }

    private sealed class StubOidcBackchannelClient : IOidcBackchannelClient
    {
        private readonly OidcAuthenticatedUser user;

        public StubOidcBackchannelClient(OidcAuthenticatedUser user)
        {
            this.user = user;
        }

        public Task<OidcExchangeResult> ExchangeCodeForUserAsync(
            OidcBackchannelRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new OidcExchangeResult(
                user,
                IdpRefreshToken: "stub-refresh-token",
                IdpAccessTokenExpiresAt: DateTimeOffset.UtcNow.AddHours(1)));
        }

        public Task<OidcRefreshAnswer> RefreshTokensAsync(
            OidcRefreshRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new OidcRefreshAnswer("stub-id-token", "stub-refresh-token", 3600));
        }

        public Task<OidcExchangeResult> ValidateRefreshAsync(
            OidcRefreshRequest request,
            OidcRefreshAnswer answer,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new OidcExchangeResult(
                user,
                IdpRefreshToken: "stub-refresh-token",
                IdpAccessTokenExpiresAt: DateTimeOffset.UtcNow.AddHours(1)));
        }
    }
}
