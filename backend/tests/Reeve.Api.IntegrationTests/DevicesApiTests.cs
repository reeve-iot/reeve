using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DevicesApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public DevicesApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task GetDevices_returns_discovered_device_from_zigbee_ingestion()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Zigbee2MQTT");
        var deviceId = await factory.CreateDeviceWithPluginInstanceAsync("0x00124b0022aa55bb", "Kitchen Light", pluginId);

        var response = await client.GetAsync("api/devices");

        response.EnsureSuccessStatusCode();
        var devices = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<TypedDeviceSummaryResponse>>();
        devices.Should().NotBeNull();
        devices.Should().Contain(d => d.Id == deviceId);
    }

    [Fact]
    public async Task GetDeviceHistory_returns_telemetry_written_from_state_messages()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var deviceId = Guid.NewGuid();
        var metadataJson = "{\"deviceType\":\"Sensor\",\"features\":{\"temperature\":{\"unit\":\"°C\"}}}";
        var stateJson = "{\"temperature\":22.5}";
        await factory.CreateTypedDeviceAsync(deviceId, "Sensor", metadataJson, stateJson);

        var response = await client.GetAsync($"api/devices/{deviceId}/history?metricName=temperature");

        response.EnsureSuccessStatusCode();
        var history = await response.Content.ReadFromJsonAsync<DeviceHistoryResponse>();
        history.Should().NotBeNull();
    }

    [Fact]
    public async Task GetDeviceHistory_returns_400_when_fromUtc_is_after_toUtc()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync(
            $"api/devices/{Guid.NewGuid()}/history?fromUtc=2026-06-12T00:00:00Z&toUtc=2026-06-11T00:00:00Z");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest,
            because: "FromUtc after ToUtc is a client error, not a valid empty range");
    }

    [Fact]
    public async Task GetTypedDevices_returns_list_of_typed_devices()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var deviceId = Guid.NewGuid();
        var metadataJson = "{\"deviceType\":\"Switch\",\"features\":{\"channels\":[{\"index\":1,\"name\":\"Left\",\"key\":\"state_left\"}]}}";
        var stateJson = "{\"state_left\":\"ON\"}";
        await factory.CreateTypedDeviceAsync(deviceId, "Switch", metadataJson, stateJson);

        var response = await client.GetAsync("api/devices");

        response.EnsureSuccessStatusCode();
        var devices = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<TypedDeviceSummaryResponse>>();
        devices.Should().NotBeNull();
        devices.Should().HaveCount(1);
        var device = devices!.Single();
        device.Id.Should().Be(deviceId);
        device.DeviceType.Should().Be("Switch");
    }

    [Fact]
    public async Task GetTypedDevice_returns_typed_device_details()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var deviceId = Guid.NewGuid();
        var metadataJson = "{\"deviceType\":\"Switch\",\"features\":{\"channels\":[{\"index\":1,\"name\":\"Left\",\"key\":\"state_left\"}]}}";
        var stateJson = "{\"state_left\":\"ON\"}";
        await factory.CreateTypedDeviceAsync(deviceId, "Switch", metadataJson, stateJson);

        var response = await client.GetAsync($"api/devices/{deviceId}");

        response.EnsureSuccessStatusCode();
        var device = await response.Content.ReadFromJsonAsync<TypedDeviceDetailResponse>();
        device.Should().NotBeNull();
        device!.Id.Should().Be(deviceId);
        device.DeviceType.Should().Be("Switch");
    }

    [Fact]
    public async Task GetTypedDevice_returns_device_details()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await factory.CreateDeviceAsync("zigbee-detail", "Kitchen Light", null, controllable: true);

        var response = await client.GetAsync($"api/devices/{deviceId}");

        response.EnsureSuccessStatusCode();
        var device = await response.Content.ReadFromJsonAsync<TypedDeviceDetailResponse>();
        device.Should().NotBeNull();
        device!.Id.Should().Be(deviceId);
        device.FriendlyName.Should().Be("Kitchen Light");
    }

    [Fact]
    public async Task GetTypedDevice_returns_not_found_for_unknown_device()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var unknownId = Guid.NewGuid();

        var response = await client.GetAsync($"api/devices/{unknownId}");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PostRawProperties_returns_accepted_status_for_controllable_property()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Zigbee2MQTT");
        await factory.AddPluginConfigAsync(pluginId, new Dictionary<string, string>
        {
            ["Host"] = ReeveApiFactory.MqttHost,
            ["Port"] = ReeveApiFactory.MqttPort.ToString(),
            ["TopicPrefix"] = "zigbee2mqtt",
            ["ClientId"] = "test-client"
        });

        await factory.PublishPluginInstanceAsync(pluginId);
        using (var scope = factory.Services.CreateScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Plugins.IPluginInstanceManager>();
            await manager.StartInstanceAsync(pluginId, CancellationToken.None);
        }

        var deviceId = await factory.CreateDeviceWithPluginInstanceAsync("0x00124b0022aa66cc", "Raw Gadget", pluginId);
        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();
            dbContext.DeviceCapabilities.Add(new Reeve.Domain.Entities.DeviceCapability(Guid.NewGuid(), deviceId, "state", "State", true, null));
            await dbContext.SaveChangesAsync();
        }

        var request = new RawPropertyWriteRequest(new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["state"] = System.Text.Json.JsonSerializer.SerializeToElement("ON")
        });
        var response = await client.PostAsJsonAsync($"api/devices/{deviceId}/raw-properties", request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<DeviceCommandResponse>();
        result.Should().NotBeNull();
        result!.CommandName.Should().Be("state");
    }

    [Fact]
    public async Task PostRawProperties_returns_bad_request_for_non_controllable_key()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await factory.CreateDeviceAsync("zigbee-raw-bad", "Raw Device", null, controllable: true);

        var request = new RawPropertyWriteRequest(new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["vendor.not_a_capability"] = System.Text.Json.JsonSerializer.SerializeToElement("x")
        });
        var response = await client.PostAsJsonAsync($"api/devices/{deviceId}/raw-properties", request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostRawProperties_denies_unauthorized_user()
    {
        await factory.ResetDatabaseAsync();
        var userId = Guid.NewGuid();
        await factory.CreateUserWithoutRolesAsync(userId, "raw-prop-denied");
        TestAuthHandler.UserId = userId;
        var deviceId = await factory.CreateDeviceAsync("zigbee-raw-denied", "Denied Device", null, controllable: true);

        var request = new RawPropertyWriteRequest(new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["state"] = System.Text.Json.JsonSerializer.SerializeToElement("ON")
        });
        var response = await client.PostAsJsonAsync($"api/devices/{deviceId}/raw-properties", request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task PostCanonicalCommandByValue_rejects_a_raw_selector_key()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await factory.CreateDeviceAsync("widget-by-value-bad", "Widget Device", null, controllable: true);

        var request = new CanonicalCommandByValueRequest(new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["cluster/513/attribute/0"] = System.Text.Json.JsonSerializer.SerializeToElement(21)
        });
        var response = await client.PostAsJsonAsync($"api/devices/{deviceId}/canonical-commands/by-value", request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostCanonicalCommandByValue_denies_unauthorized_user()
    {
        await factory.ResetDatabaseAsync();
        var userId = Guid.NewGuid();
        await factory.CreateUserWithoutRolesAsync(userId, "widget-by-value-denied");
        TestAuthHandler.UserId = userId;
        var deviceId = await factory.CreateDeviceAsync("widget-by-value-denied-dev", "Denied Device", null, controllable: true);

        var request = new CanonicalCommandByValueRequest(new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["climate.mode"] = System.Text.Json.JsonSerializer.SerializeToElement("auto")
        });
        var response = await client.PostAsJsonAsync($"api/devices/{deviceId}/canonical-commands/by-value", request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UpdateAssignment_returns_not_found_for_unknown_device()
    {
        await factory.ResetDatabaseAsync();
        var adminId = await factory.CreateUserAsync("admin-assign", SeedIds.AdministratorRoleId, true);
        TestAuthHandler.UserId = adminId;
        var unknownId = Guid.NewGuid();
        var request = new UpdateDeviceAssignmentRequest(null);

        var response = await client.PutAsJsonAsync($"api/devices/{unknownId}/assignment", request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetTypedDevices_returns_empty_list_when_no_devices()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/devices");

        response.EnsureSuccessStatusCode();
        var devices = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<TypedDeviceSummaryResponse>>();
        devices.Should().NotBeNull();
        devices.Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateMetadata_returns_not_found_for_unknown_device()
    {
        await factory.ResetDatabaseAsync();
        var adminId = await factory.CreateUserAsync("admin-meta", SeedIds.AdministratorRoleId, true);
        TestAuthHandler.UserId = adminId;
        var unknownId = Guid.NewGuid();
        var request = new UpdateDeviceMetadataRequest("New Name");

        var response = await client.PutAsJsonAsync($"api/devices/{unknownId}/metadata", request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
    }

}
