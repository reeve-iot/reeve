using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.MultiReplicaOidc;

[Collection("IntegrationTests")]
public sealed class OidcNativeCrossReplicaApiTests : IAsyncLifetime
{
    private const string Issuer = "https://auth.example.com/application/o/reeve/";
    private const string BindingVerifier = "reeve-native-oidc-golden-verifier";
    private const string BindingChallenge = "qSLRL5Zg0WSzIajIOcXkYc1X2XBu2r5ZeyX8GgyMB3o";

    private readonly MultiReplicaTotpTestFixture fixture = new();
    private readonly string oidcSubject = $"oidc-native-xrep-{Guid.NewGuid():N}";

    private TotpReplicaApiFactory replicaA = null!;
    private TotpReplicaApiFactory replicaB = null!;
    private TotpReplicaApiFactory replicaC = null!;

    public async ValueTask InitializeAsync()
    {
        await fixture.InitializeAsync();

        var stub = new StubBackchannel(new OidcAuthenticatedUser(
            Subject: oidcSubject,
            Email: $"{oidcSubject}@example.com",
            EmailVerified: true,
            DisplayName: "OIDC Native Cross-Replica User",
            UserName: null,
            ProviderName: "Authentik",
            IdpRoles: Array.Empty<string>()));

        replicaA = NewReplica(stub, sharedEncryptor: null);
        _ = replicaA.Services;
        var sharedEncryptor = replicaA.Services.GetRequiredService<TotpSecretEncryptor>();
        replicaB = NewReplica(stub, sharedEncryptor);
        _ = replicaB.Services;
        replicaC = NewReplica(stub, sharedEncryptor);
        _ = replicaC.Services;
    }

    public async ValueTask DisposeAsync()
    {
        try { await replicaA.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        try { await replicaB.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        try { await replicaC.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        await fixture.DisposeAsync();
    }

    private TotpReplicaApiFactory NewReplica(IOidcBackchannelClient stub, TotpSecretEncryptor? sharedEncryptor)
    {
        return new TotpReplicaApiFactory(fixture, sharedEncryptor, stub);
    }

    [Fact]
    public async Task Start_callback_and_exchange_each_land_on_a_different_replica_and_still_succeed()
    {
        using var scopeA = replicaA.Services.CreateScope();
        using var scopeB = replicaB.Services.CreateScope();
        using var scopeC = replicaC.Services.CreateScope();
        var storeA = scopeA.ServiceProvider.GetRequiredService<IOidcHandoffStore>();
        var storeB = scopeB.ServiceProvider.GetRequiredService<IOidcHandoffStore>();
        var storeC = scopeC.ServiceProvider.GetRequiredService<IOidcHandoffStore>();

        new[] { storeA, storeB, storeC }.Should().OnlyHaveUniqueItems(
            "the three legs must run on three separate hosts — one shared instance would make the " +
            "cross-replica claim untestable");

        var (adminId, _) = await replicaA.SeedTestUserWithPasswordAsync(
            $"xrep-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, "XrepAdminPass!123");
        TestAuthHandler.UserId = adminId;

        using var adminClient = replicaA.CreateClient();
        var putResponse = await adminClient.PutAsJsonAsync(
            "/api/integrations/oidc",
            new UpdateOidcSettingsRequest(
                Enabled: true,
                DisableLocalLogin: false,
                Providers: new[]
                {
                    new OidcProviderConfigurationRequest(
                        Id: Guid.NewGuid(),
                        Name: "Authentik",
                        Issuer: Issuer,
                        MetadataAddress: $"{Issuer}.well-known/openid-configuration",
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
        putResponse.StatusCode.Should().Be(HttpStatusCode.OK, await putResponse.Content.ReadAsStringAsync());

        var listed = await adminClient.GetAsync("/api/auth/oidc/providers");
        listed.StatusCode.Should().Be(HttpStatusCode.OK, await listed.Content.ReadAsStringAsync());
        var providers = await listed.Content.ReadFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>();
        var providerId = providers!.Single(p => p.Name == "Authentik").Id;

        var (userId, _) = await replicaA.SeedTestUserWithPasswordAsync(
            $"xrep-user-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, "XrepUserPass!123");

        using (var scope = replicaA.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
            dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(
                Guid.NewGuid(), userId, Issuer, oidcSubject, "Authentik", clock.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        TestAuthHandler.UserId = userId;

        var noRedirects = new WebApplicationFactoryClientOptions { AllowAutoRedirect = false };

        using var browserA = replicaA.CreateClient(noRedirects);
        var startResponse = await browserA.GetAsync(
            $"/api/auth/oidc/start?providerId={providerId:D}&client=native&bindingChallenge={Uri.EscapeDataString(BindingChallenge)}");
        startResponse.StatusCode.Should().Be(HttpStatusCode.Found);
        var state = ExtractQueryParameter(startResponse.Headers.Location!.ToString(), "state");
        var cookieHeader = string.Join("; ", startResponse.Headers.GetValues("Set-Cookie")
            .Select(value => value.Split(';', 2)[0]));

        using var browserB = replicaB.CreateClient(noRedirects);
        using var callbackRequest = new HttpRequestMessage(
            HttpMethod.Get, $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state!)}");
        callbackRequest.Headers.Add("Cookie", cookieHeader);
        callbackRequest.Headers.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        var callbackResponse = await browserB.SendAsync(callbackRequest);

        callbackResponse.StatusCode.Should().Be(HttpStatusCode.Found,
            $"the callback must succeed on a replica that never saw the start request. " +
            $"Server error: {replicaB.LastUnhandledException}");
        var handoff = ExtractQueryParameter(callbackResponse.Headers.Location!.ToString(), "handoff");
        handoff.Should().NotBeNullOrWhiteSpace();

        using var appClientC = replicaC.CreateClient();
        var exchangeResponse = await appClientC.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange", new OidcNativeExchangeRequest(handoff!, BindingVerifier));

        exchangeResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            $"a hand-off minted on replica B must be redeemable on replica C. Server error: {replicaC.LastUnhandledException}");
        var payload = await exchangeResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        payload!.User!.Id.Should().Be(userId);

        using var appClientA = replicaA.CreateClient();
        var replay = await appClientA.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange", new OidcNativeExchangeRequest(handoff!, BindingVerifier));
        replay.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "single-use is a cluster-wide property, not a per-replica one");
    }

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

    private sealed class StubBackchannel(OidcAuthenticatedUser user) : IOidcBackchannelClient
    {
        public Task<OidcExchangeResult> ExchangeCodeForUserAsync(OidcBackchannelRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OidcExchangeResult(user, "stub-refresh-token", DateTimeOffset.UtcNow.AddHours(1)));

        public Task<OidcRefreshAnswer> RefreshTokensAsync(OidcRefreshRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OidcRefreshAnswer("stub-id-token", "stub-refresh-token", 3600));

        public Task<OidcExchangeResult> ValidateRefreshAsync(OidcRefreshRequest request, OidcRefreshAnswer answer, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OidcExchangeResult(user, answer.RefreshToken, DateTimeOffset.UtcNow.AddHours(1)));
    }
}
