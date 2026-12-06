using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Api.IntegrationTests.Plugins;

[Collection("IntegrationTests")]
public sealed class PluginDiagnosticsCustomDataApiTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public PluginDiagnosticsCustomDataApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task DownloadDiagnostics_zigbee2mqtt_payload_contains_custom_keys_under_pluginCustomData()
    {
        var adminId = await factory.CreateUserAsync("diag-customdata-z2m", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Z2M CustomData Test");
        await factory.AddPluginConfigAsync(instanceId, new Dictionary<string, string>
        {
            ["Host"] = ReeveApiFactory.MqttHost,
            ["Port"] = ReeveApiFactory.MqttPort.ToString(),
            ["TopicPrefix"] = "zigbee2mqtt",
            ["ClientId"] = $"reeve-zigbee2mqtt-customdata-{instanceId:N}",
        });

        await factory.PublishPluginInstanceAsync(instanceId);
        using (var scope = factory.Services.CreateScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IPluginInstanceManager>();
            await manager.StartInstanceAsync(instanceId, CancellationToken.None);
        }

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        payload["pluginCustomData"].Should().NotBeNull(
            "Zigbee2MqttPlugin implements IPluginDiagnostics, so pluginCustomData must be merged into the HTTP response (BuildAsync seam)");
        var customData = payload["pluginCustomData"]!.AsObject();

        customData.ContainsKey("bridgeOnline").Should().BeTrue(
            "Z2M CollectAsync must contribute bridgeOnline");
        customData.ContainsKey("lastMessageAt").Should().BeTrue(
            "Z2M CollectAsync must contribute lastMessageAt (fallback clause: key present even if value is null)");
        customData.ContainsKey("deviceCount").Should().BeTrue(
            "Z2M CollectAsync must contribute deviceCount (fallback clause: key present even if value is null)");
        customData.ContainsKey("permitJoinActive").Should().BeTrue(
            "Z2M CollectAsync must contribute permitJoinActive (fallback clause: key present even if value is null)");

        customData.ContainsKey("_error").Should().BeFalse(
            "CollectAsync completed without timing out or throwing; the response must not be an error envelope");
    }

    [Fact]
    public async Task DownloadDiagnostics_haMqttDiscovery_payload_contains_custom_keys_under_pluginCustomData()
    {
        var adminId = await factory.CreateUserAsync("diag-customdata-ha", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("ha-mqtt-discovery", "HA MQTT Discovery CustomData Test");
        await factory.AddPluginConfigAsync(instanceId, new Dictionary<string, string>
        {
            ["Host"] = ReeveApiFactory.MqttHost,
            ["Port"] = ReeveApiFactory.MqttPort.ToString(),
            ["DiscoveryPrefix"] = "homeassistant",
            ["ClientId"] = $"reeve-ha-customdata-{instanceId:N}",
        });

        await factory.PublishPluginInstanceAsync(instanceId);
        using (var scope = factory.Services.CreateScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IPluginInstanceManager>();
            await manager.StartInstanceAsync(instanceId, CancellationToken.None);
        }

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        payload["pluginCustomData"].Should().NotBeNull(
            "HaMqttDiscoveryPlugin implements IPluginDiagnostics, so pluginCustomData must be merged into the HTTP response (BuildAsync seam)");
        var customData = payload["pluginCustomData"]!.AsObject();

        customData.ContainsKey("topicsSubscribed").Should().BeTrue(
            "HA MQTT Discovery CollectAsync must contribute topicsSubscribed");
        customData.ContainsKey("configsParsed").Should().BeTrue(
            "HA MQTT Discovery CollectAsync must contribute configsParsed");

        customData["topicsSubscribed"].Should().NotBeNull(
            "topicsSubscribed must always be a non-null integer (it reads from HaDeviceRegistry.TopicsSubscribed)");
        customData["configsParsed"].Should().NotBeNull(
            "configsParsed must always be a non-null integer (it reads from HaDeviceRegistry.ConfigsParsed)");

        customData.ContainsKey("_error").Should().BeFalse(
            "CollectAsync completed without timing out or throwing; the response must not be an error envelope");
    }

    [Fact]
    public async Task DownloadDiagnostics_esphome_payload_contains_custom_keys_under_pluginCustomData()
    {
        var adminId = await factory.CreateUserAsync("diag-customdata-esphome", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("esphome", "ESPHome CustomData Test");
        await factory.AddPluginConfigAsync(instanceId, new Dictionary<string, string>
        {
            ["MdnsEnabled"] = "false",
            ["MdnsScanIntervalMinutes"] = "5",
        });

        await factory.PublishPluginInstanceAsync(instanceId);
        using (var scope = factory.Services.CreateScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IPluginInstanceManager>();
            await manager.StartInstanceAsync(instanceId, CancellationToken.None);
        }

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        payload["pluginCustomData"].Should().NotBeNull(
            "ESPHomePlugin implements IPluginDiagnostics, so pluginCustomData must be merged into the HTTP response (BuildAsync seam)");
        var customData = payload["pluginCustomData"]!.AsObject();

        customData.ContainsKey("discoveredNodeCount").Should().BeTrue(
            "ESPHome CollectAsync must contribute discoveredNodeCount");
        customData.ContainsKey("connectedNodeIds").Should().BeTrue(
            "ESPHome CollectAsync must contribute connectedNodeIds");
        customData.ContainsKey("lastDiscoveryAt").Should().BeTrue(
            "ESPHome CollectAsync must contribute lastDiscoveryAt (fallback clause: key present even if value is null)");

        customData["discoveredNodeCount"].Should().NotBeNull(
            "discoveredNodeCount must always be a non-null integer (initial value: 0)");
        customData["connectedNodeIds"].Should().NotBeNull(
            "connectedNodeIds must always be a non-null array (initial value: [])");

        customData.ContainsKey("_error").Should().BeFalse(
            "CollectAsync completed without timing out or throwing; the response must not be an error envelope");
    }

    [Fact]
    public async Task DownloadDiagnostics_for_plugin_without_IPluginDiagnostics_omits_pluginCustomData()
    {
        var adminId = await factory.CreateUserAsync("diag-customdata-control", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Control: No IPluginDiagnostics");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        payload.ContainsKey("pluginCustomData").Should().BeFalse(
            "Plugins that do not implement IPluginDiagnostics must not produce a pluginCustomData property in the JSON response — this guards against the merge accidentally being invoked for the wrong plugins.");
    }
}
