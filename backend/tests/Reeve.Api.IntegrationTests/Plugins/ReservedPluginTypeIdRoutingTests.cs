using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Api.IntegrationTests.Plugins;

[Collection("IntegrationTests")]
public sealed class ReservedPluginTypeIdRoutingTests(ReeveApiFactory factory) : IDisposable
{
    private const int PluginMarkerStatus = 418;
    private const string PluginMarkerBody = "PLUGIN-WON";

    private readonly List<WebApplicationFactory<Program>> derivedHosts = [];

    public void Dispose()
    {
        foreach (var host in derivedHosts)
        {
            host.Dispose();
        }
    }

    [Theory]
    [InlineData("types", "GET", "api/plugins/types")]
    [InlineData("instances", "GET", "api/plugins/instances")]
    [InlineData("repositories", "GET", "api/plugins/repositories")]
    [InlineData("marketplace", "GET", "api/plugins/marketplace/search?query=x")]
    [InlineData("diagnostics", "GET", "api/plugins/diagnostics/iframe-allowlist")]
    [InlineData("config-flow", "POST", "api/plugins/config-flow/start")]
    [InlineData("oauth", "GET", "api/plugins/oauth/callback?code=c&state=s")]
    public async Task Host_endpoint_wins_over_a_plugin_claiming_the_reserved_id(
        string pluginTypeId, string method, string path)
    {
        var client = ClientServingEndpointPluginFor(pluginTypeId);

        var response = await client.SendAsync(Request(method, path));

        (await PluginServedAsync(response)).Should().BeFalse(
            $"the host endpoint {method} /{path} must answer, not a plugin registered as '{pluginTypeId}'");
    }

    [Theory]
    [InlineData("instances", "DELETE", "api/plugins/instances")]
    [InlineData("instances", "GET", "api/plugins/instances/not-a-guid")]
    [InlineData("oauth", "GET", "api/plugins/oauth/callback/extra")]
    [InlineData("types", "POST", "api/plugins/types")]
    public async Task Unclaimed_paths_under_the_reserved_prefix_fall_through_to_the_plugin(
        string pluginTypeId, string method, string path)
    {
        var client = ClientServingEndpointPluginFor(pluginTypeId);

        var response = await client.SendAsync(Request(method, path));

        (await PluginServedAsync(response)).Should().BeTrue(
            $"{method} /{path} matches no host endpoint, so the catch-all serves it from the plugin instead");
    }

    private static HttpRequestMessage Request(string method, string path)
    {
        var message = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PUT" or "PATCH")
        {
            message.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        }

        return message;
    }

    private static async Task<bool> PluginServedAsync(HttpResponseMessage response) =>
        (int)response.StatusCode == PluginMarkerStatus
        && (await response.Content.ReadAsStringAsync()).Contains(PluginMarkerBody);

    private HttpClient ClientServingEndpointPluginFor(string pluginTypeId)
    {
        var plugin = new MarkerEndpointPlugin();
        var derived = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddSingleton<IPluginInstanceManager>(new SingleEndpointManager(pluginTypeId, plugin))));

        derivedHosts.Add(derived);
        return derived.CreateClient();
    }

    private sealed class MarkerEndpointPlugin : IHttpEndpointPlugin
    {
        public Task<HttpEndpointResponse> HandleRequestAsync(HttpEndpointRequest request, CancellationToken ct) =>
            Task.FromResult(new HttpEndpointResponse(
                PluginMarkerStatus, new Dictionary<string, string>(), PluginMarkerBody));

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SingleEndpointManager(string pluginTypeId, IHttpEndpointPlugin endpoint) : IPluginInstanceManager
    {
        public IHttpEndpointPlugin? GetRunningEndpointPlugin(string typeId) =>
            string.Equals(typeId, pluginTypeId, StringComparison.OrdinalIgnoreCase) ? endpoint : null;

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
        public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins() => [];
        public IReadOnlyCollection<(Guid InstanceId, string PluginTypeId, IPeerCallHandler Handler)> GetPeerCallableInstances() => [];
        public IReadOnlyCollection<Reeve.PluginAbstractions.Discovery.IDiscoveryProvider> GetDiscoveryProviders() => [];
        public PluginHealthReport GetHealth(Guid instanceId) => new(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow);
        public PluginRuntimeHealthSnapshot GetHealthSnapshot(Guid instanceId) => throw new NotSupportedException();
        public string? GetPluginTypeId(Guid instanceId) => null;
        public Task<string?> GetPluginTypeIdAsync(Guid instanceId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task StopAllAsync(CancellationToken ct) => Task.CompletedTask;
        public string? GetLoadedAssemblySha(string assemblyPath) => null;
        public IEnumerable<string> GetLoadedAssemblyPaths() => [];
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
