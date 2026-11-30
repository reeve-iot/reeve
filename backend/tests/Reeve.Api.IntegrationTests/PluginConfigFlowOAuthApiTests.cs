using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Contracts;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.TestInfrastructure.MockOAuthProvider;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginConfigFlowOAuthApiTests : IAsyncLifetime
{
    private const string OAuthPluginTypeId = "stub-config-flow-oauth";
    private const string MockClientId = "test-client-id";
    private const string MockClientSecret = "super-secret-must-not-leak-to-browser";

    private readonly ReeveApiFactory factory;
    private HttpClient client = null!;
    private MockOAuthProviderServer? mockProvider;
    private WebApplicationFactory<Program> derivedFactory = null!;

    public PluginConfigFlowOAuthApiTests(ReeveApiFactory factory)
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
                services.AddHttpClient(Reeve.Infrastructure.Plugins.OAuth.OAuthClientTokenRefreshRunner.RefreshClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => new MockProviderForwardingHandler(providerBaseUrl));

                services.RemoveAll<PluginRegistry>();
                services.AddSingleton<PluginRegistry>(_ =>
                {
                    var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
                    {
                        [OAuthPluginTypeId] = new StubOAuth2ConfigFlowPluginFactory(
                            authEndpoint: "https://mock-oauth-provider/authorize",
                            tokenEndpoint: "https://mock-oauth-provider/token",
                            clientId: MockClientId,
                            clientSecret: MockClientSecret),
                    };
                    return new PluginRegistry(factories, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
                });

                builder.UseSetting("Plugins:OAuth:PublicBaseUrl", "http://localhost");
            });
        });

        client = derivedFactory.CreateClient(new WebApplicationFactoryClientOptions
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
    public async Task OAuth2_step_authorization_code_reaches_SubmitAsync_and_final_config_contains_token()
    {
        var adminId = await factory.CreateUserAsync(
            "configflow-ac-f7-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var startResp = await client.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest(OAuthPluginTypeId));
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var start = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        start.Should().NotBeNull();
        var flowId = start!.FlowId;
        start.Step.Mode.Should().Be("OAuth2");
        start.Step.OAuthAuthorizationUrl.Should().NotBeNullOrWhiteSpace();

        var startJson = await startResp.Content.ReadAsStringAsync();
        startJson.Should().NotContain(MockClientSecret,
            "client secret must never be sent to the browser");

        var qs = HttpUtility.ParseQueryString(new Uri(start.Step.OAuthAuthorizationUrl!).Query);
        var state = qs["state"]!;
        var codeChallenge = qs["code_challenge"]!;
        var code = await GetCodeFromMockProviderAsync(state, codeChallenge);

        var callbackResp = await client.GetAsync(
            $"/api/plugins/oauth/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}");
        callbackResp.StatusCode.Should().Be(HttpStatusCode.OK);
        callbackResp.Headers.GetValues("Content-Security-Policy").Should().ContainSingle()
            .Which.Should().Contain("script-src 'sha256-");

        var submitResp = await client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest(start.Step.Id, new Dictionary<string, object?>()));
        submitResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var submit = await submitResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        submit.Should().NotBeNull();
        submit!.Done.Should().BeTrue(
            "after the OAuth2 step delivers tokens, the stub returns Finish on the next /submit");
        submit.PluginInstanceId.Should().NotBeNull().And.NotBe(Guid.Empty);

        using var scope = derivedFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var integrationKey = submit.PluginInstanceId!.Value.ToString("N");
        var row = await db.IntegrationSettings.AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == integrationKey && s.SettingKey == "settings");

        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.TryGetProperty("access_token", out var accessTokenEl).Should().BeTrue(
            "FinalConfig from the plugin's SubmitAsync must propagate access_token into integration_settings");
        var tokenString = accessTokenEl.GetString();
        tokenString.Should().NotBeNullOrEmpty();
        tokenString.Should().NotContain(MockClientSecret,
            "the client secret must never appear in the persisted config");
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

    private sealed class StubOAuth2ConfigFlowPluginFactory(string authEndpoint, string tokenEndpoint, string clientId, string clientSecret)
        : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => OAuthPluginTypeId;
        public string DisplayName => "Stub OAuth2 Config Flow";
        public string Description => "OAuth integration test stub.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ConfigFlowStep? StartStep => ConfigFlowStep.OAuth2(
            id: "oauth-step",
            title: "Authorise with provider",
            definition: new OAuth2StepDefinition(
                AuthorizationEndpoint: new Uri(authEndpoint),
                TokenEndpoint: new Uri(tokenEndpoint),
                ClientId: clientId,
                ClientSecret: clientSecret,
                Scopes: ["read", "write"],
                Pkce: true));

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException("Stub plugin does not run as an instance.");

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context,
            CancellationToken ct)
        {
            if (context.OAuth is null)
            {
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error(
                    "OAuth context was not propagated to SubmitAsync."));
            }

            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>
            {
                ["access_token"] = context.OAuth.AccessToken,
            }));
        }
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
