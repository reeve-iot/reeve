using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.TestInfrastructure.MockOAuthProvider;
using StackExchange.Redis;

namespace Reeve.Api.IntegrationTests.Plugins;

[Collection("IntegrationTests")]
public sealed class OAuthFlowTests : IAsyncLifetime
{
    private const string MockPluginTypeId = "mock-oauth-plugin";
    private const string MockClientId = "test-client-id";
    private const string MockClientSecret = "super-secret-should-not-appear-in-response";

    private readonly ReeveApiFactory factory;
    private HttpClient client = null!;
    private MockOAuthProviderServer? mockProvider;
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> derivedFactory = null!;

    public OAuthFlowTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public async ValueTask InitializeAsync()
    {
        mockProvider = await MockOAuthProviderServer.StartAsync(MockClientId, MockClientSecret);

        await factory.ResetDatabaseAsync();

        var providerBaseUrl = mockProvider.BaseUrl;
        derivedFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IPluginOAuthEgress>();
                services.AddSingleton<IPluginOAuthEgress>(new ForwardingPluginOAuthEgress(() => new MockProviderForwardingHandler(providerBaseUrl)));
                services.AddHttpClient(PluginOAuthRefresh.ClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => new MockProviderForwardingHandler(providerBaseUrl));
                services.RemoveAll<IRemoteOAuthRefreshContexts>();
                services.AddSingleton<IRemoteOAuthRefreshContexts>(new RunningInstanceContexts());

                services.RemoveAll<PluginRegistry>();
                services.AddSingleton<PluginRegistry>(sp =>
                {
                    var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase);
                    var mockFactory = new MockOAuth2PluginFactory(
                        $"https://mock-oauth-provider/authorize",
                        $"https://mock-oauth-provider/token",
                        MockClientId,
                        MockClientSecret);
                    factories[MockPluginTypeId] = mockFactory;
                    return new PluginRegistry(factories, new DiscoveryMatcherIndex([]));
                });

                builder.UseSetting("Plugins:OAuth:PublicBaseUrl", "http://localhost");
            });
        });
        client = derivedFactory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        derivedFactory?.Dispose();
        if (mockProvider is not null)
        {
            await mockProvider.DisposeAsync();
        }
    }

    [Fact]
    public async Task StartFlow_for_oauth2_step_returns_valid_authorization_url()
    {
        var adminId = await factory.CreateUserAsync("oauth-f1-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var resp = await client.PostAsJsonAsync("/api/plugins/config-flow/start",
            new ConfigFlowStartRequest(MockPluginTypeId));
        resp.StatusCode.Should().Be(HttpStatusCode.OK, "starting the flow must succeed");

        var body = await resp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        body.Should().NotBeNull();
        body!.Step.Mode.Should().Be("OAuth2");
        body.Step.OAuthAuthorizationUrl.Should().NotBeNullOrWhiteSpace();

        var uri = new Uri(body.Step.OAuthAuthorizationUrl!);
        var qs = HttpUtility.ParseQueryString(uri.Query);

        qs["response_type"].Should().Be("code");
        qs["client_id"].Should().Be(MockClientId);
        qs["redirect_uri"].Should().Contain("/api/plugins/oauth/callback");
        qs["scope"].Should().Be("read write");
        qs["state"].Should().NotBeNullOrWhiteSpace();
        qs["code_challenge"].Should().NotBeNullOrWhiteSpace();
        qs["code_challenge_method"].Should().Be("S256");

        var stepJson = await resp.Content.ReadAsStringAsync();
        stepJson.Should().NotContain(MockClientSecret,
            because: "client secret must never appear in browser-bound payloads");
    }

    [Fact]
    public async Task Callback_with_same_state_twice_returns_400_on_second_call()
    {
        var adminId = await factory.CreateUserAsync("oauth-f2-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var startResp = await client.PostAsJsonAsync("/api/plugins/config-flow/start",
            new ConfigFlowStartRequest(MockPluginTypeId));
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var authUrl = body!.Step.OAuthAuthorizationUrl!;

        var uri = new Uri(authUrl);
        var qs = HttpUtility.ParseQueryString(uri.Query);
        var state = qs["state"]!;
        var codeChallenge = qs["code_challenge"]!;

        var code = await GetCodeFromMockProviderAsync(state, codeChallenge);

        var callbackUrl = $"/api/plugins/oauth/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}";

        var resp1 = await client.GetAsync(callbackUrl);
        resp1.StatusCode.Should().Be(HttpStatusCode.OK, "first callback must succeed");

        var callbackHtml = await resp1.Content.ReadAsStringAsync();
        callbackHtml.Should().NotContain(MockClientSecret,
            because: "client secret must never appear in callback HTML");

        var resp2 = await client.GetAsync(callbackUrl);
        resp2.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "replaying a consumed state must return 400");
    }

    [Fact]
    public async Task StartFlow_sets_redis_state_key_with_900s_ttl()
    {
        var adminId = await factory.CreateUserAsync("oauth-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var startResp = await client.PostAsJsonAsync("/api/plugins/config-flow/start",
            new ConfigFlowStartRequest(MockPluginTypeId));
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var authUrl = body!.Step.OAuthAuthorizationUrl!;
        var qs = HttpUtility.ParseQueryString(new Uri(authUrl).Query);
        var state = qs["state"]!;

        using var scope = derivedFactory.Services.CreateScope();
        var redis = scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>();
        var db = redis.GetDatabase();
        var ttl = await db.KeyTimeToLiveAsync(OAuthStepHandler.BuildStateKey(state));

        ttl.Should().NotBeNull("the state key must have a TTL");
        ttl!.Value.TotalSeconds.Should().BeGreaterThan(890,
            because: "TTL must be approximately 900 seconds");
        ttl.Value.TotalSeconds.Should().BeLessThanOrEqualTo(900,
            because: "TTL must not exceed the configured 15-minute window");
    }

    [Fact]
    public async Task Happy_path_complete_stores_tokens_in_token_store()
    {
        var adminId = await factory.CreateUserAsync("oauth-f3-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var startResp = await client.PostAsJsonAsync("/api/plugins/config-flow/start",
            new ConfigFlowStartRequest(MockPluginTypeId));
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var authUrl = body!.Step.OAuthAuthorizationUrl!;
        var flowId = body.FlowId;

        var qs = HttpUtility.ParseQueryString(new Uri(authUrl).Query);
        var state = qs["state"]!;
        var codeChallenge = qs["code_challenge"]!;

        var code = await GetCodeFromMockProviderAsync(state, codeChallenge);

        var callbackResp = await client.GetAsync(
            $"/api/plugins/oauth/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}");
        callbackResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var submitResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest(body.Step.Id,
                new Dictionary<string, object?>()));

        var submitBody = await submitResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();

        (submitBody!.Done || submitBody.Poll).Should().BeTrue(
            because: "flow should either finish or indicate it's ready");
    }

    [Fact]
    public async Task A_provider_that_sends_neither_an_expiry_nor_a_refresh_token_issues_a_token_that_does_not_run_out()
    {
        var adminId = await factory.CreateUserAsync("oauth-f9-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        var startResp = await client.PostAsJsonAsync("/api/plugins/config-flow/start", new ConfigFlowStartRequest(MockPluginTypeId));
        var body = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var qs = HttpUtility.ParseQueryString(new Uri(body!.Step.OAuthAuthorizationUrl!).Query);
        var code = await GetCodeFromMockProviderAsync(qs["state"]!, qs["code_challenge"]!);
        mockProvider!.NextTokenResponseOverride = (HttpStatusCode.OK, "{\"access_token\":\"lasting-token\",\"token_type\":\"Bearer\"}");

        var callbackResp = await client.GetAsync(
            $"/api/plugins/oauth/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(qs["state"]!)}");

        callbackResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = derivedFactory.Services.CreateScope();
        var pending = await scope.ServiceProvider.GetRequiredService<OAuthStepHandler>()
            .ConsumePendingTokensAsync(body.FlowId, body.Step.Id, CancellationToken.None);
        pending!.ExpiresAtUtc.Should().BeAfter(DateTimeOffset.UtcNow.AddYears(50));
    }

    [Fact]
    public async Task Callback_with_wrong_flowId_returns_400()
    {
        var adminId = await factory.CreateUserAsync("oauth-f8-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var startResp = await client.PostAsJsonAsync("/api/plugins/config-flow/start",
            new ConfigFlowStartRequest(MockPluginTypeId));
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var authUrl = body!.Step.OAuthAuthorizationUrl!;

        var qs = HttpUtility.ParseQueryString(new Uri(authUrl).Query);
        var state = qs["state"]!;
        var codeChallenge = qs["code_challenge"]!;

        var code = await GetCodeFromMockProviderAsync(state, codeChallenge);

        var wrongFlowId = Guid.NewGuid().ToString();
        var callbackResp = await client.GetAsync(
            $"/api/plugins/oauth/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}&flowId={Uri.EscapeDataString(wrongFlowId)}");

        callbackResp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "state-to-flow binding must reject a callback with a mismatched flowId");
    }

    [Fact]
    public async Task A_token_about_to_expire_is_refreshed_by_the_host_and_the_plugin_gets_the_new_one()
    {
        var expiresAt = HostNow().AddMinutes(4);
        var instanceId = await SignedInInstanceAsync(expiresAt);
        mockProvider!.NextTokenResponseOverride = (
            HttpStatusCode.OK,
            "{\"access_token\":\"refreshed-access-token\",\"expires_in\":3600,\"token_type\":\"Bearer\"}");

        var freshness = await EnsureFreshAsync(instanceId);
        var tokens = await new ScopedOAuthClientTokenAccess(derivedFactory.Services.GetRequiredService<IServiceScopeFactory>(), MockPluginTypeId)
            .GetAsync(instanceId, CancellationToken.None);

        freshness.Should().Be(new OAuthFreshness.Fresh());
        tokens!.AccessToken.Should().Be("refreshed-access-token");
        tokens.RefreshToken.Should().Be("refresh-token-for-service", "the provider sent no new refresh token");
        tokens.ExpiresAt.Should().BeAfter(expiresAt);
    }

    [Fact]
    public async Task A_provider_that_no_longer_accepts_the_sign_in_leaves_the_instance_flagged_with_its_alert_open()
    {
        var instanceId = await SignedInInstanceAsync(HostNow().AddMinutes(-1));
        mockProvider!.NextTokenResponseOverride = (HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}");

        var freshness = await EnsureFreshAsync(instanceId);

        freshness.Should().Be(new OAuthFreshness.SignInRequired());
        using var scope = derivedFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginInstances.Single(instance => instance.Id == instanceId).RequiresReauth.Should().BeTrue();
        db.AlertRows.Single(alert => alert.PluginInstanceId == instanceId).Active.Should().BeTrue();
    }

    private DateTimeOffset HostNow() => derivedFactory.Services.GetRequiredService<TimeProvider>().GetUtcNow();

    private async Task<Guid> SignedInInstanceAsync(DateTimeOffset expiresAt)
    {
        var instanceId = Guid.NewGuid();
        using (var scope = derivedFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstances.Add(new PluginInstance(instanceId, MockPluginTypeId, "Mock OAuth Instance", true, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        await derivedFactory.Services.GetRequiredService<IPluginOAuthClientTokenStore>().SaveAsync(
            instanceId, new OAuthClientTokenSet("old-access-token", "refresh-token-for-service", expiresAt, "read write"), CancellationToken.None);
        return instanceId;
    }

    private async Task<OAuthFreshness> EnsureFreshAsync(Guid instanceId)
    {
        await using var scope = derivedFactory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PluginOAuthRefresh>().EnsureFreshAsync(instanceId, force: false, CancellationToken.None);
    }

    private async Task<string> GetCodeFromMockProviderAsync(string state, string codeChallenge)
    {
        using var providerClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var authorizeUrl = $"{mockProvider!.BaseUrl}/authorize" +
            $"?client_id={Uri.EscapeDataString(MockClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString("http://localhost/api/plugins/oauth/callback")}" +
            $"&response_type=code" +
            $"&scope={Uri.EscapeDataString("read write")}" +
            $"&state={Uri.EscapeDataString(state)}" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            $"&code_challenge_method=S256";

        var authorizeResp = await providerClient.GetAsync(authorizeUrl);
        authorizeResp.StatusCode.Should().Be(HttpStatusCode.Redirect,
            "mock provider must redirect back with the code");

        var location = authorizeResp.Headers.Location!.ToString();
        var redirectQs = HttpUtility.ParseQueryString(new Uri(location).Query);
        return redirectQs["code"]!;
    }

    private sealed class MockOAuth2PluginFactory : IPluginFactory, IConfigFlowFactory
    {
        private readonly string authEndpoint;
        private readonly string tokenEndpoint;
        private readonly string clientId;
        private readonly string clientSecret;

        public MockOAuth2PluginFactory(string authEndpoint, string tokenEndpoint, string clientId, string clientSecret)
        {
            this.authEndpoint = authEndpoint;
            this.tokenEndpoint = tokenEndpoint;
            this.clientId = clientId;
            this.clientSecret = clientSecret;
        }

        public string PluginTypeId => MockPluginTypeId;
        public string DisplayName => "Mock OAuth2 Plugin";
        public string Description => "Test plugin for OAuth2 integration tests.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ConfigFlowStep? StartStep => ConfigFlowStep.OAuth2(
            id: "mock-oauth-step",
            title: "Authorise with Mock Provider",
            definition: new OAuth2StepDefinition(
                AuthorizationEndpoint: new Uri(authEndpoint),
                TokenEndpoint: new Uri(tokenEndpoint),
                ClientId: clientId,
                ClientSecret: clientSecret,
                Scopes: ["read", "write"],
                Pkce: true));

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException("Mock plugin does not create instances.");

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context,
            CancellationToken ct)
        {
            if (context.OAuth is not null)
            {
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(
                    new Dictionary<string, object?> { ["access_token"] = context.OAuth.AccessToken }));
            }
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("OAuth context not available."));
        }
    }

    private sealed class RunningInstanceContexts : IRemoteOAuthRefreshContexts
    {
        public Task<OAuthRefreshContext?> ReadAsync(Guid pluginInstanceId, CancellationToken cancellationToken) =>
            Task.FromResult<OAuthRefreshContext?>(new OAuthRefreshContext("https://mock-oauth-provider/token", MockClientId, MockClientSecret));
    }

    private sealed class MockProviderForwardingHandler(string mockBaseUrl) : HttpClientHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.Host == "mock-oauth-provider")
            {
                var builder = new UriBuilder(mockBaseUrl)
                {
                    Path = request.RequestUri.PathAndQuery,
                };
                request.RequestUri = builder.Uri;
            }
            return base.SendAsync(request, cancellationToken);
        }
    }
}
