using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Api.IntegrationTests.Plugins;

[Collection("IntegrationTests")]
public sealed class PluginDiagnosticsCustomDataTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public PluginDiagnosticsCustomDataTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task DownloadDiagnostics_z2m_returns_200_OK()
    {
        var adminId = await factory.CreateUserAsync("probe-200-z2m", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "200 Z2M");
        await factory.AddPluginConfigAsync(instanceId, new Dictionary<string, string>
        {
            ["Host"] = ReeveApiFactory.MqttHost,
            ["Port"] = ReeveApiFactory.MqttPort.ToString(),
            ["TopicPrefix"] = "zigbee2mqtt",
            ["ClientId"] = $"probe-200-{instanceId:N}",
        });

        await factory.PublishPluginInstanceAsync(instanceId);
        using (var scope = factory.Services.CreateScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IPluginInstanceManager>();
            await manager.StartInstanceAsync(instanceId, CancellationToken.None);
        }

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "an authenticated admin caller with a valid instance id must receive 200 OK from the diagnostics endpoint");
    }

    [Fact]
    public async Task DownloadDiagnostics_unknown_instanceId_returns_404()
    {
        var adminId = await factory.CreateUserAsync("probe-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var unknownId = Guid.NewGuid();

        var response = await client.GetAsync($"/api/plugins/instances/{unknownId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "requesting diagnostics for a non-existent plugin instance id must return 404 (PluginInstanceNotFoundException -> NotFound)");
    }

    [Fact]
    public async Task DownloadDiagnostics_unauthenticated_returns_401()
    {
        var savedUserId = TestAuthHandler.UserId;
        try
        {
            TestAuthHandler.UserId = Guid.Empty;

            var instanceId = Guid.NewGuid();

            var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                "an unauthenticated caller must receive 401 before the service layer is reached");
        }
        finally
        {
            TestAuthHandler.UserId = savedUserId;
        }
    }

    [Fact]
    public async Task DownloadDiagnostics_household_member_returns_403()
    {
        var memberId = await factory.CreateUserAsync("probe-403-member", SeedIds.HouseholdMemberRoleId);
        var adminId = await factory.CreateUserAsync("probe-403-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        TestAuthHandler.UserId = adminId;
        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "403 Target");

        TestAuthHandler.UserId = memberId;
        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a caller without integrations.manage permission must receive 403 from the diagnostics endpoint (BuildAsync -> EnsurePermissionAsync)");
    }

    [Fact]
    public async Task DownloadDiagnostics_200_response_has_json_content_type()
    {
        var adminId = await factory.CreateUserAsync("probe-ct", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "ContentType");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType.Should().NotBeNull(
            "the response must carry a Content-Type header");
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json",
            "the diagnostics endpoint must return application/json — clients parse the payload as JSON");
    }

    [Fact]
    public async Task DownloadDiagnostics_espHome_three_sequential_runs_all_produce_three_keys()
    {
        var adminId = await factory.CreateUserAsync("probe-esphome-3x", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("esphome", "ESPHome Determinism");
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

        for (var run = 1; run <= 3; run++)
        {
            var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

            response.StatusCode.Should().Be(HttpStatusCode.OK,
                $"run {run}/3: ESPHome diagnostics must return 200 OK");

            var body = await response.Content.ReadAsStringAsync();
            var payload = JsonNode.Parse(body)!.AsObject();

            payload["pluginCustomData"].Should().NotBeNull(
                $"run {run}/3: pluginCustomData must be present for ESPHome");

            var customData = payload["pluginCustomData"]!.AsObject();

            customData.ContainsKey("discoveredNodeCount").Should().BeTrue(
                $"run {run}/3: discoveredNodeCount must be present");
            customData.ContainsKey("connectedNodeIds").Should().BeTrue(
                $"run {run}/3: connectedNodeIds must be present");
            customData.ContainsKey("lastDiscoveryAt").Should().BeTrue(
                $"run {run}/3: lastDiscoveryAt must be present (key present even when null)");

            customData.ContainsKey("_error").Should().BeFalse(
                $"run {run}/3: no error envelope — CollectAsync must not throw or time out");
        }
    }

    [Theory]
    [InlineData("zigbee2mqtt", "Host", "127.0.0.1", "Port", "1883", "TopicPrefix", "zigbee2mqtt", "ClientId", "kshape-z2m")]
    public async Task DownloadDiagnostics_z2m_pluginCustomData_all_keys_are_strings(
        string pluginTypeId,
        string k1, string v1, string k2, string v2, string k3, string v3, string k4, string v4)
    {
        var adminId = await factory.CreateUserAsync($"kshape-{pluginTypeId}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync(pluginTypeId, $"KeyShape {pluginTypeId}");
        await factory.AddPluginConfigAsync(instanceId, new Dictionary<string, string>
        {
            [k1] = v1.Replace("127.0.0.1", ReeveApiFactory.MqttHost).Replace("1883", ReeveApiFactory.MqttPort.ToString()),
            [k2] = v2.Replace("127.0.0.1", ReeveApiFactory.MqttHost).Replace("1883", ReeveApiFactory.MqttPort.ToString()),
            [k3] = v3,
            [k4] = $"{v4}-{instanceId:N}",
        });

        await factory.PublishPluginInstanceAsync(instanceId);
        using (var scope = factory.Services.CreateScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IPluginInstanceManager>();
            await manager.StartInstanceAsync(instanceId, CancellationToken.None);
        }

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var rawJson = await response.Content.ReadAsStringAsync();

        JsonNode? root = null;
        var parseAction = () => root = JsonNode.Parse(rawJson);
        parseAction.Should().NotThrow("the diagnostics endpoint must emit valid JSON");

        var payload = root!.AsObject();
        payload["pluginCustomData"].Should().NotBeNull(
            $"plugin {pluginTypeId} implements IPluginDiagnostics so pluginCustomData must be present");

        var customDataNode = payload["pluginCustomData"]!;
        customDataNode.GetValueKind().Should().Be(JsonValueKind.Object,
            "pluginCustomData must be a JSON object (not array or primitive)");

        var customDataObj = customDataNode.AsObject();

        foreach (var kv in customDataObj)
        {
            kv.Key.Should().NotBeNullOrEmpty(
                "each key in pluginCustomData must be a non-empty string");

            if (kv.Value is not null)
            {
                var serialised = string.Empty;
                var serAction = () => serialised = kv.Value.ToJsonString();
                serAction.Should().NotThrow(
                    $"pluginCustomData['{kv.Key}'] must be JSON-serializable");
                serialised.Should().NotBeNullOrEmpty();
            }
        }
    }

    [Fact]
    public async Task DownloadDiagnostics_esphome_pluginCustomData_all_keys_are_strings()
    {
        var adminId = await factory.CreateUserAsync("kshape-esphome", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("esphome", "KeyShape ESPHome");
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

        var rawJson = await response.Content.ReadAsStringAsync();
        var root = JsonNode.Parse(rawJson)!.AsObject();

        root["pluginCustomData"].Should().NotBeNull();
        var customData = root["pluginCustomData"]!.AsObject();

        customData.GetValueKind().Should().Be(JsonValueKind.Object,
            "pluginCustomData must be a JSON object");

        foreach (var kv in customData)
        {
            kv.Key.Should().NotBeNullOrEmpty("each key in pluginCustomData must be non-empty string");
            if (kv.Value is not null)
            {
                var serAction = () => kv.Value.ToJsonString();
                serAction.Should().NotThrow($"pluginCustomData['{kv.Key}'] must be JSON-serializable");
            }
        }
    }

    [Fact]
    public async Task DownloadDiagnostics_z2m_and_ha_custom_data_do_not_leak_across_instances()
    {
        var adminId = await factory.CreateUserAsync("isolation", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var z2mId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Isolation Z2M");
        await factory.AddPluginConfigAsync(z2mId, new Dictionary<string, string>
        {
            ["Host"] = ReeveApiFactory.MqttHost,
            ["Port"] = ReeveApiFactory.MqttPort.ToString(),
            ["TopicPrefix"] = "zigbee2mqtt-isolation",
            ["ClientId"] = $"isolation-z2m-{z2mId:N}",
        });

        var haId = await factory.CreatePluginInstanceAsync("ha-mqtt-discovery", "Isolation HA");
        await factory.AddPluginConfigAsync(haId, new Dictionary<string, string>
        {
            ["Host"] = ReeveApiFactory.MqttHost,
            ["Port"] = ReeveApiFactory.MqttPort.ToString(),
            ["DiscoveryPrefix"] = "homeassistant-isolation",
            ["ClientId"] = $"isolation-ha-{haId:N}",
        });

        await factory.PublishPluginInstanceAsync(z2mId);
        await factory.PublishPluginInstanceAsync(haId);
        using (var scope = factory.Services.CreateScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<IPluginInstanceManager>();
            await manager.StartInstanceAsync(z2mId, CancellationToken.None);
            await manager.StartInstanceAsync(haId, CancellationToken.None);
        }

        var z2mResponse = await client.GetAsync($"/api/plugins/instances/{z2mId}/diagnostics");
        var haResponse = await client.GetAsync($"/api/plugins/instances/{haId}/diagnostics");

        z2mResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        haResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var z2mPayload = JsonNode.Parse(await z2mResponse.Content.ReadAsStringAsync())!.AsObject();
        var haPayload = JsonNode.Parse(await haResponse.Content.ReadAsStringAsync())!.AsObject();

        var z2mData = z2mPayload["pluginCustomData"]!.AsObject();
        var haData = haPayload["pluginCustomData"]!.AsObject();

        haData.ContainsKey("bridgeOnline").Should().BeFalse(
            "HA MQTT Discovery must not expose the Z2M key 'bridgeOnline' — cross-plugin data must not leak");
        haData.ContainsKey("permitJoinActive").Should().BeFalse(
            "HA MQTT Discovery must not expose the Z2M key 'permitJoinActive'");
        haData.ContainsKey("deviceCount").Should().BeFalse(
            "HA MQTT Discovery must not expose the Z2M key 'deviceCount'");

        z2mData.ContainsKey("topicsSubscribed").Should().BeFalse(
            "Z2M must not expose the HA MQTT Discovery key 'topicsSubscribed'");
        z2mData.ContainsKey("configsParsed").Should().BeFalse(
            "Z2M must not expose the HA MQTT Discovery key 'configsParsed'");

        z2mPayload["pluginTypeId"]!.GetValue<string>().Should().Be("zigbee2mqtt",
            "the Z2M diagnostics response must refer to the Z2M instance");
        haPayload["pluginTypeId"]!.GetValue<string>().Should().Be("ha-mqtt-discovery",
            "the HA diagnostics response must refer to the HA instance");
    }
}
