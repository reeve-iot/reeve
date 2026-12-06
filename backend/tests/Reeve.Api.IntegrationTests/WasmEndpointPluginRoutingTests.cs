using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WasmEndpointPluginRoutingTests : IDisposable
{
    private readonly ReeveApiFactory factory;

    private readonly List<WebApplicationFactory<Program>> derivedHosts = [];

    public WasmEndpointPluginRoutingTests(ReeveApiFactory factory) => this.factory = factory;

    public void Dispose()
    {
        foreach (var host in derivedHosts)
        {
            host.Dispose();
        }
    }

    private HttpClient ClientWithManager(IPluginInstanceManager manager)
    {
        var derived = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(manager);
            }));

        derivedHosts.Add(derived);
        return derived.CreateClient();
    }

    [Fact]
    public async Task Granted_running_endpoint_plugin_answers_the_request()
    {
        var plugin = new FakeEndpointPlugin((req, _) => Task.FromResult(
            new HttpEndpointResponse(
                200,
                new Dictionary<string, string> { ["Cache-Control"] = "no-store", ["X-Echo-Path"] = req.Path },
                $"hello {req.Path}")));
        var client = ClientWithManager(new FakeManager("acme.endpoint", plugin));

        var response = await client.GetAsync("api/plugins/acme.endpoint/ping");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("hello ping");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.Contains("X-Echo-Path").Should().BeFalse();
    }

    [Fact]
    public async Task Absent_or_ungranted_endpoint_plugin_is_404()
    {
        var client = ClientWithManager(new FakeManager("acme.endpoint", endpoint: null));

        var response = await client.GetAsync("api/plugins/acme.endpoint/ping");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Request_body_and_query_are_marshaled_to_the_handler()
    {
        HttpEndpointRequest? seen = null;
        var plugin = new FakeEndpointPlugin((req, _) =>
        {
            seen = req;
            return Task.FromResult(new HttpEndpointResponse(201, new Dictionary<string, string>(), "ok"));
        });
        var client = ClientWithManager(new FakeManager("acme.endpoint", plugin));

        var response = await client.PostAsync(
            "api/plugins/acme.endpoint/items?tag=a", new StringContent("payload-123"));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        seen.Should().NotBeNull();
        seen!.Method.Should().Be("POST");
        seen.Path.Should().Be("items");
        seen.Query.Should().Be("tag=a");
        seen.Body.Should().Be("payload-123");
    }

    [Fact]
    public async Task Caller_credential_headers_are_stripped_before_reaching_the_plugin()
    {
        HttpEndpointRequest? seen = null;
        var plugin = new FakeEndpointPlugin((req, _) =>
        {
            seen = req;
            return Task.FromResult(new HttpEndpointResponse(200, new Dictionary<string, string>(), "ok"));
        });
        var client = ClientWithManager(new FakeManager("acme.endpoint", plugin));

        var message = new HttpRequestMessage(HttpMethod.Get, "api/plugins/acme.endpoint/ping");
        message.Headers.TryAddWithoutValidation("Authorization", "Bearer live_access_token_value");
        message.Headers.TryAddWithoutValidation("Cookie", "rv_session=live-session-id");
        message.Headers.TryAddWithoutValidation("Proxy-Authorization", "Basic c2VjcmV0");
        message.Headers.TryAddWithoutValidation("Accept", "application/json");

        var response = await client.SendAsync(message);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        seen.Should().NotBeNull();
        seen!.Headers.Keys.Should().NotContain(k => string.Equals(k, "Authorization", StringComparison.OrdinalIgnoreCase));
        seen.Headers.Keys.Should().NotContain(k => string.Equals(k, "Cookie", StringComparison.OrdinalIgnoreCase));
        seen.Headers.Keys.Should().NotContain(k => string.Equals(k, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase));
        seen.Headers.Values.Should().NotContain(v => v.Contains("live_access_token_value"));
        seen.Headers.Values.Should().NotContain(v => v.Contains("live-session-id"));
        seen.Headers.Should().ContainKey("Accept");
    }

    private sealed class FakeEndpointPlugin(
        Func<HttpEndpointRequest, CancellationToken, Task<HttpEndpointResponse>> handler) : IHttpEndpointPlugin
    {
        public Task<HttpEndpointResponse> HandleRequestAsync(HttpEndpointRequest request, CancellationToken ct) =>
            handler(request, ct);

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeManager(string pluginTypeId, IHttpEndpointPlugin? endpoint) : IPluginInstanceManager
    {
        public IHttpEndpointPlugin? GetRunningEndpointPlugin(string typeId) =>
            string.Equals(typeId, pluginTypeId, StringComparison.Ordinal) ? endpoint : null;

        public Task StartInstanceAsync(Guid instanceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> StartInstanceWithResultAsync(Guid instanceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> StopInstanceWithResultAsync(Guid instanceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> ReloadPluginInstanceWithResultAsync(Guid instanceId, CancellationToken ct) => throw new NotSupportedException();
        public Task StopInstanceAsync(Guid instanceId, CancellationToken ct) => throw new NotSupportedException();
        public Task RestartInstanceAsync(Guid instanceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> RestartInstanceWithResultAsync(Guid instanceId, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<IAsyncDisposable> BeginSwapAsync(IReadOnlyCollection<Guid> instanceIds, CancellationToken ct)
            => throw new NotSupportedException();
        public Task ReloadPluginInstanceAsync(Guid instanceId, CancellationToken ct) => throw new NotSupportedException();
        public bool IsInstanceRunning(Guid instanceId) => false;
        public IReadOnlyCollection<Guid> GetRunningInstanceIds(string pluginTypeId) => [];
        public IInputPlugin? GetInputPlugin(Guid instanceId) => null;
        public IDeviceEventSink? GetDeviceEventSink(Guid instanceId) => null;
        public IOutputPlugin? GetOutputPlugin(Guid instanceId) => null;
        public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins() => Array.Empty<(Guid, IOutputPlugin)>();
        public IReadOnlyCollection<(Guid InstanceId, string PluginTypeId, IPeerCallHandler Handler)> GetPeerCallableInstances() => [];
        public IReadOnlyCollection<Reeve.PluginAbstractions.Discovery.IDiscoveryProvider> GetDiscoveryProviders() => [];
        public PluginHealthReport GetHealth(Guid instanceId) => new(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow);
        public PluginRuntimeHealthSnapshot GetHealthSnapshot(Guid instanceId) => throw new NotSupportedException();
        public string? GetPluginTypeId(Guid instanceId) => null;
        public Task<string?> GetPluginTypeIdAsync(Guid instanceId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task StopAllAsync(CancellationToken ct) => Task.CompletedTask;
        public string? GetLoadedAssemblySha(string assemblyPath) => null;
        public IEnumerable<string> GetLoadedAssemblyPaths() => Array.Empty<string>();
        public void MarkRequiresRestart(Guid instanceId, string? reason) { }
        public string? GetRequiresRestart(Guid instanceId) => null;
        public void MarkHostUpgradeRequired(Guid instanceId, string? reason) { }
        public string? GetHostUpgradeRequired(Guid instanceId) => null;
        public void MarkArtifactRejected(Guid instanceId, string? reason) { }
        public string? GetArtifactRejected(Guid instanceId) => null;
        public void ClearRemedy(Guid instanceId) { }
        public IReevePlugin? GetPlugin(Guid instanceId) => null;
        public PluginIncarnation? GetPluginIncarnation(Guid instanceId) => null;
        public Reeve.PluginAbstractions.Repairs.IRepairFlowFactory? GetRepairFlowFactory(Guid instanceId) => null;
    }
}
