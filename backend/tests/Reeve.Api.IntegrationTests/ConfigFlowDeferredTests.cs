using System.Net;
using System.Net.Http.Json;
using System.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Contracts;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.TestInfrastructure.MockOAuthProvider;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ConfigFlowDeferredTests : IAsyncLifetime
{
    private readonly ReeveApiFactory factory;
    private HttpClient client = null!;

    public ConfigFlowDeferredTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public ValueTask InitializeAsync()
    {
        client = factory.CreateClient();
        return new ValueTask(factory.ResetDatabaseAsync());
    }

    public ValueTask DisposeAsync()
    {
        client.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task OAuthProviderError_CallbackReturns400_FlowRemainsInProgress()
    {
        const string OAuthPluginTypeId = "stub-config-flow-oauth-error";
        const string MockClientId = "mock-client-id";
        const string MockClientSecret = "mock-client-secret";

        var mockProvider = await MockOAuthProviderServer.StartAsync(MockClientId, MockClientSecret);

        await factory.ResetDatabaseAsync();

        var providerBaseUrl = mockProvider.BaseUrl;
        await using var derivedFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IPluginOAuthEgress>();
                services.AddSingleton<IPluginOAuthEgress>(new ForwardingPluginOAuthEgress(() => new MockProviderForwardingHandler(providerBaseUrl)));

                services.RemoveAll<PluginRegistry>();
                services.AddSingleton<PluginRegistry>(_ =>
                {
                    var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
                    {
                        [OAuthPluginTypeId] = new StubOAuthErrorFlowPluginFactory(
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

        using var derivedClient = derivedFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var adminId = await factory.CreateUserAsync(
            "probe-f7-error-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var startResp = await derivedClient.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest(OAuthPluginTypeId));
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var start = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        start.Should().NotBeNull();
        var flowId = start!.FlowId;
        start.Step.Mode.Should().Be("OAuth2");

        var qs = HttpUtility.ParseQueryString(new Uri(start.Step.OAuthAuthorizationUrl!).Query);
        var state = qs["state"]!;

        var callbackErrorResp = await derivedClient.GetAsync(
            $"/api/plugins/oauth/callback?error=access_denied&error_description=The+user+denied+access&state={Uri.EscapeDataString(state)}");

        callbackErrorResp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the callback must surface a 400 when the OAuth provider returns an authorization error");

        var submitAfterErrorResp = await derivedClient.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest(start.Step.Id, new Dictionary<string, object?>()));
        submitAfterErrorResp.StatusCode.Should().Be(HttpStatusCode.OK,
            "a /submit after a failed OAuth callback must not 404 — the flow is still in progress");

        var submitAfterError = await submitAfterErrorResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        submitAfterError.Should().NotBeNull();
        submitAfterError!.Poll.Should().BeTrue(
            "with no tokens parked, the orchestrator must return Poll so the user can retry the consent (edge case)");

        await mockProvider.DisposeAsync();
    }

    [Fact]
    public async Task AbortDuringPolling_DeletesFlowState_AndSubsequentSubmitReturns404()
    {
        const string PollingPluginTypeId = "stub-polling-abort";
        const int PollIntervalMs = 100;

        await factory.ResetDatabaseAsync();
        AbortPollingPluginFactory.ResetAll();

        await using var derivedFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<PluginRegistry>();
                services.AddSingleton<PluginRegistry>(_ =>
                {
                    var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
                    {
                        [PollingPluginTypeId] = new AbortPollingPluginFactory(PollIntervalMs),
                    };
                    return new PluginRegistry(factories, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
                });
            });
        });

        using var derivedClient = derivedFactory.CreateClient();

        var adminId = await factory.CreateUserAsync(
            "probe-2-abort-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var startResp = await derivedClient.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest(PollingPluginTypeId));
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var start = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var flowId = start!.FlowId;

        var submitResp = await derivedClient.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("wait-step", new Dictionary<string, object?>()));
        submitResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var submit = await submitResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        submit!.Poll.Should().BeTrue("first submit should be Poll");

        var abortResp = await derivedClient.PostAsync(
            $"/api/plugins/config-flow/{flowId}/abort", null);
        abortResp.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "abort must return 204 No Content");

        using var scope = derivedFactory.Services.CreateScope();
        var redis = scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>();
        var db = redis.GetDatabase();
        var key = RedisConfigFlowStore.FlowKey(flowId);
        var exists = await db.KeyExistsAsync(key);
        exists.Should().BeFalse(
            "the Redis flow-state key must be deleted immediately after /abort (no stale state)");

        var submitAfterAbortResp = await derivedClient.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("wait-step", new Dictionary<string, object?>()));
        ((int)submitAfterAbortResp.StatusCode).Should().BeInRange(400, 499,
            "submitting to an aborted flow must return a 4xx — the flow state was deleted by /abort");
    }

    private sealed class StubOAuthErrorFlowPluginFactory(
        string authEndpoint, string tokenEndpoint, string clientId, string clientSecret)
        : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "stub-config-flow-oauth-error";
        public string DisplayName => "Stub OAuth2 Error-path Config Flow";
        public string Description => "OAuth error-path stub.";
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
                Scopes: ["read"],
                Pkce: true));

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException("Error-path stub does not run as an instance.");

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct)
        {
            if (context.OAuth is null)
            {
                return Task.FromResult<ConfigFlowResult>(
                    new ConfigFlowResult.Error("OAuth context missing in the error-path test."));
            }

            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(
                new Dictionary<string, object?> { ["access_token"] = context.OAuth.AccessToken }));
        }
    }

    private sealed class AbortPollingPluginFactory : IPluginFactory, IConfigFlowFactory
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> CallCounts = new();
        private readonly int pollIntervalMs;

        public AbortPollingPluginFactory(int pollIntervalMs) => this.pollIntervalMs = pollIntervalMs;

        public static void ResetAll() => CallCounts.Clear();

        public string PluginTypeId => "stub-polling-abort";
        public string DisplayName => "Stub Polling Abort Plugin";
        public string Description => "Polling-abort stub.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ConfigFlowStep? StartStep => ConfigFlowStep.Polling(
            id: "wait-step",
            title: "Waiting",
            pollIntervalMs: pollIntervalMs,
            description: "Polling…");

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException("Abort stub does not run as an instance.");

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct)
        {
            CallCounts.AddOrUpdate(context.FlowId, 1, (_, c) => c + 1);
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Poll("wait-step", pollIntervalMs));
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
