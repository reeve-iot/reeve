using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginRequiredFieldsTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public PluginRequiredFieldsTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> ArrangeAdminAsync(string name)
    {
        var id = await factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = id;
        return id;
    }

    [Fact]
    public async Task CreateInstance_omitting_required_field_returns_400()
    {
        await ArrangeAdminAsync("required-fields-create-missing-admin");

        var response = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "stub-flat-plugin",
            "Missing Host",
            false,
            new Dictionary<string, string>()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the server must reject a create request that omits a required config field");
    }

    [Fact]
    public async Task CreateInstance_missing_required_field_response_names_the_field()
    {
        await ArrangeAdminAsync("required-fields-create-names-field-admin");

        var response = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "stub-flat-plugin",
            "Missing Host",
            false,
            new Dictionary<string, string>()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        root.TryGetProperty("missingFields", out var missingFields).Should().BeTrue(
            "the 400 body must contain a 'missingFields' property listing the missing required field names");

        var fieldNames = missingFields.EnumerateArray().Select(e => e.GetString()).ToArray();
        fieldNames.Should().Contain("host",
            "the 400 body must identify 'host' as the missing required field");
    }

    [Fact]
    public async Task CreateInstance_whitespace_required_field_returns_400()
    {
        await ArrangeAdminAsync("required-fields-create-whitespace-admin");

        var response = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "stub-flat-plugin",
            "Whitespace Host",
            false,
            new Dictionary<string, string> { ["host"] = "   " }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a whitespace-only value for a required field must also be rejected");
    }

    [Fact]
    public async Task CreateInstance_error_code_is_plugin_required_fields_missing()
    {
        await ArrangeAdminAsync("required-fields-create-errorcode-admin");

        var response = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "stub-flat-plugin",
            "Missing Host",
            false,
            new Dictionary<string, string>()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);

        doc.RootElement.TryGetProperty("errorCode", out var errorCode).Should().BeTrue(
            "the 400 body must carry a stable machine-readable 'errorCode'");
        errorCode.GetString().Should().Be("plugin_required_fields_missing");
    }

    [Fact]
    public async Task CreateInstance_all_required_fields_present_returns_201()
    {
        await ArrangeAdminAsync("required-fields-create-ok-admin");

        var response = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "stub-flat-plugin",
            "Valid Flat Plugin",
            false,
            new Dictionary<string, string> { ["host"] = "my-mqtt-host" }));

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            "a create request that satisfies all required fields must succeed");

        var result = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        result.Should().NotBeNull();
        result!.PluginTypeId.Should().Be("stub-flat-plugin");
        result.DisplayName.Should().Be("Valid Flat Plugin");
    }

    [Fact]
    public async Task CreateInstance_plugin_with_no_required_fields_empty_config_returns_201()
    {
        await ArrangeAdminAsync("required-fields-create-noreq-admin");

        var response = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "notifications",
            "Notifications No Required",
            false,
            new Dictionary<string, string>()));

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            "plugins with no required fields must still be creatable with an empty config");
    }

    [Fact]
    public async Task UpdateInstance_omitting_required_field_returns_400()
    {
        await ArrangeAdminAsync("required-fields-update-missing-admin");

        var createResponse = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "stub-flat-plugin",
            "Flat Plugin For Update",
            false,
            new Dictionary<string, string> { ["host"] = "initial-host" }));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        var instanceId = created!.Id;

        var updateResponse = await client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}", new UpdatePluginInstanceRequest(
            "Updated Name",
            false,
            new Dictionary<string, string>()));

        updateResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the server must reject an update request that omits a required config field");
    }

    [Fact]
    public async Task UpdateInstance_missing_required_field_response_names_the_field()
    {
        await ArrangeAdminAsync("required-fields-update-names-field-admin");

        var createResponse = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "stub-flat-plugin",
            "Flat Plugin Update Field Names",
            false,
            new Dictionary<string, string> { ["host"] = "initial-host" }));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<PluginInstanceResponse>();

        var updateResponse = await client.PutAsJsonAsync($"/api/plugins/instances/{created!.Id}", new UpdatePluginInstanceRequest(
            "Updated Name",
            false,
            new Dictionary<string, string>()));

        updateResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var body = await updateResponse.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);

        doc.RootElement.TryGetProperty("missingFields", out var missingFields).Should().BeTrue(
            "the 400 body must contain a 'missingFields' property");

        var fieldNames = missingFields.EnumerateArray().Select(e => e.GetString()).ToArray();
        fieldNames.Should().Contain("host");
    }

    [Fact]
    public async Task UpdateInstance_all_required_fields_present_returns_200()
    {
        await ArrangeAdminAsync("required-fields-update-ok-admin");

        var createResponse = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "stub-flat-plugin",
            "Flat Plugin Update OK",
            false,
            new Dictionary<string, string> { ["host"] = "initial-host" }));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<PluginInstanceResponse>();

        var updateResponse = await client.PutAsJsonAsync($"/api/plugins/instances/{created!.Id}", new UpdatePluginInstanceRequest(
            "Updated Display Name",
            false,
            new Dictionary<string, string> { ["host"] = "new-mqtt-host" }));

        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "an update that satisfies all required fields must succeed");

        var result = await updateResponse.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        result.Should().NotBeNull();
        result!.DisplayName.Should().Be("Updated Display Name");
    }

    [Fact]
    public async Task CreateInstance_zigbee2mqtt_empty_config_names_only_the_broker_host_as_missing()
    {
        await ArrangeAdminAsync("required-fields-z2m-missing-admin");

        var response = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "zigbee2mqtt",
            "Z2M Empty Config",
            false,
            new Dictionary<string, string>()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the broker host feeds the instance's egress grant, so its declared default is never filled in for the user");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("missingFields").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("Host");
    }

    [Fact]
    public async Task CreateInstance_zigbee2mqtt_with_only_the_host_fills_the_other_required_fields_with_their_defaults()
    {
        await ArrangeAdminAsync("required-fields-z2m-defaults-admin");

        var response = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "zigbee2mqtt",
            "Z2M Host Only",
            false,
            new Dictionary<string, string> { ["Host"] = "mqtt.local" }));

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var created = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        created!.Config.Should().Contain(new Dictionary<string, string>
        {
            ["Host"] = "mqtt.local",
            ["Port"] = "1883",
            ["TopicPrefix"] = "zigbee2mqtt",
            ["ClientId"] = "reeve-zigbee2mqtt",
        });
    }
}
